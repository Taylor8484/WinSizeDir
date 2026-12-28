// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace FolderSize.Storage;

/// <summary>
/// The databases of one volume in one directory, as numbered generations (SPEC §4,
/// "disposable staging generation", "atomic generation switch"):
/// <code>
/// &lt;key&gt;.g000001.db      a generation (with its -wal and -shm while open)
/// &lt;key&gt;.current        the published generation number, replaced atomically
/// </code>
/// A database file is never renamed. A staging generation is built under its final name
/// and becomes current only when the pointer file is replaced, which is a single rename.
/// After a crash at any point, the pointer names either the old or the new generation, and
/// <see cref="CleanUp"/> deletes every other generation.
/// </summary>
public sealed partial class IndexDirectory
{
    private readonly string _directory;
    private readonly string _key;

    /// <summary>
    /// Uses <paramref name="directory"/> for the volume with key <paramref name="volumeKey"/>, with
    /// whatever permissions it has or inherits. For tests and the harness; anything that indexes
    /// real data uses <see cref="OpenProtected"/>.
    /// </summary>
    /// <param name="directory">The directory; created if needed.</param>
    /// <param name="volumeKey">A file-name-safe key for the volume (letters, digits, '-').</param>
    public IndexDirectory(string directory, string volumeKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        if (string.IsNullOrEmpty(volumeKey) || !SafeKey().IsMatch(volumeKey))
        {
            throw new ArgumentException("The volume key must be letters, digits and '-'.", nameof(volumeKey));
        }

        _directory = Path.GetFullPath(directory);
        _key = volumeKey;
        Directory.CreateDirectory(_directory);
    }

    /// <summary>
    /// The same, in a directory only SYSTEM and Administrators can use: created that way, or
    /// refused if it exists and is not (see <see cref="ProtectedDirectory"/>). Needs elevation.
    /// </summary>
    /// <param name="directory">A full path on a local drive; its parent must exist.</param>
    /// <param name="volumeKey">A file-name-safe key for the volume (letters, digits, '-').</param>
    /// <param name="service">The SID of the service that may use it too, or null (see <see cref="ProtectedDirectory"/>).</param>
    /// <returns>The index directory.</returns>
    /// <exception cref="System.Security.SecurityException">The directory is not safe to use.</exception>
    public static IndexDirectory OpenProtected(string directory, string volumeKey, System.Security.Principal.SecurityIdentifier? service = null)
    {
        ProtectedDirectory.CreateOrVerify(directory, service);
        return new IndexDirectory(directory, volumeKey);
    }

    /// <summary>Path of the pointer file.</summary>
    public string PointerPath => Path.Combine(_directory, _key + ".current");

    /// <summary>Path of generation <paramref name="generation"/>.</summary>
    /// <param name="generation">A generation number, 1 or more.</param>
    /// <returns>The database path.</returns>
    public string PathOf(long generation)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(generation, 1);
        return Path.Combine(_directory, string.Create(CultureInfo.InvariantCulture, $"{_key}.g{generation:D6}.db"));
    }

    /// <summary>The published generation, or null when there is none or the pointer is unreadable.</summary>
    /// <returns>The generation number or null.</returns>
    public long? Current()
    {
        try
        {
            string text = File.ReadAllText(PointerPath).Trim();
            return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long g) && g >= 1 && File.Exists(PathOf(g)) ? g : null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    /// <summary>A generation number not used by any file in the directory.</summary>
    /// <returns>The next generation number.</returns>
    public long NextGeneration()
    {
        long max = Current() ?? 0;
        foreach ((long g, string _) in Generations())
        {
            max = Math.Max(max, g);
        }

        return checked(max + 1);
    }

    /// <summary>
    /// Publishes generation <paramref name="generation"/>: checks that it is a ready index of
    /// this schema, then replaces the pointer file with one naming it. Older generations
    /// are deleted afterwards, best effort; whatever remains is removed by <see cref="CleanUp"/>.
    /// </summary>
    /// <param name="generation">A finished generation.</param>
    public void Publish(long generation)
    {
        string path = PathOf(generation);
        using (SqliteConnection db = Sqlite.Open(path, SqliteOpenMode.ReadWrite))
        {
            if (Sqlite.GetMeta(db, Schema.Keys.Status) != Schema.Status.Ready
                || Sqlite.GetMeta(db, Schema.Keys.SchemaVersion) != Sqlite.Text(Schema.Version))
            {
                throw new InvalidOperationException($"Generation {generation} is not a ready index of schema {Schema.Version}; not publishing.");
            }

            // Everything committed is in the main file before the switch.
            Sqlite.Execute(db, "PRAGMA wal_checkpoint(TRUNCATE);");
        }

        string temporary = PointerPath + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            byte[] text = System.Text.Encoding.ASCII.GetBytes(Sqlite.Text(generation));
            stream.Write(text);
            stream.Flush(flushToDisk: true);
        }

        // One rename replaces the pointer (MoveFileEx with MOVEFILE_REPLACE_EXISTING): the
        // pointer is either the old file or the new one, never a partial write.
        File.Move(temporary, PointerPath, overwrite: true);
        CleanUp();
    }

    /// <summary>
    /// Gives up the published generation and deletes every file. The pointer goes first, so after
    /// a crash there is no index rather than the unwanted one.
    /// </summary>
    /// <exception cref="IOException">The pointer is in use; nothing was deleted.</exception>
    public void Discard()
    {
        File.Delete(PointerPath);
        CleanUp();
    }

    /// <summary>
    /// Deletes every generation except the published one, and a leftover temporary pointer.
    /// Files still open by another process are left for the next call.
    /// </summary>
    /// <returns>How many generation files were deleted.</returns>
    public int CleanUp()
    {
        long? current = Current();
        int deleted = 0;
        foreach ((long g, string file) in Generations())
        {
            if (g == current)
            {
                continue;
            }

            foreach (string f in new[] { file, file + "-wal", file + "-shm", file + "-journal" })
            {
                try
                {
                    if (File.Exists(f))
                    {
                        File.Delete(f);
                        deleted++;
                    }
                }
                catch (IOException)
                {
                    // In use; a later clean-up removes it.
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }

        try
        {
            File.Delete(PointerPath + ".tmp");
        }
        catch (IOException)
        {
        }

        return deleted;
    }

    private IEnumerable<(long Generation, string Path)> Generations()
    {
        foreach (string file in Directory.EnumerateFiles(_directory, _key + ".g*.db"))
        {
            Match m = GenerationName().Match(Path.GetFileName(file));
            if (m.Success && string.Equals(m.Groups[1].Value, _key, StringComparison.Ordinal))
            {
                yield return (long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), file);
            }
        }
    }

    [GeneratedRegex("^[A-Za-z0-9-]+$")]
    private static partial Regex SafeKey();

    [GeneratedRegex(@"^([A-Za-z0-9-]+)\.g(\d{6,})\.db$")]
    private static partial Regex GenerationName();
}
