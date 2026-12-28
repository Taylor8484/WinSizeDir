// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace FolderSize.Storage;

/// <summary>
/// Reads totals from a published index while its single writer, <see cref="IndexStore"/>, keeps
/// it current. A read sees the last committed batch, never part of one. Any thread may call it.
/// </summary>
public sealed class IndexQuery : IDisposable
{
    private const int DatabaseDamaged = 11; // SQLITE_CORRUPT
    private const int NotADatabase = 26; // SQLITE_NOTADB

    private readonly SqliteConnection _db;
    private readonly Lock _lock = new();

    private IndexQuery(SqliteConnection db) => _db = db;

    /// <summary>Opens an index for reading. Open it with <see cref="IndexStore.Open"/> first, which checks that it is usable.</summary>
    /// <param name="path">The database file.</param>
    /// <returns>The reader.</returns>
    public static IndexQuery Open(string path)
    {
        SqliteConnection db = Sqlite.Open(path, SqliteOpenMode.ReadOnly);
        try
        {
            Sqlite.Execute(db, "PRAGMA cache_size = -2048;"); // One row per question needs little.
            return new IndexQuery(db);
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    /// <summary>The stored totals of a directory, or null when it is not a directory of the index.</summary>
    /// <param name="directory">The directory reference.</param>
    /// <returns>Its totals or null.</returns>
    public Totals? GetTotals(ulong directory)
    {
        lock (_lock)
        {
            return IndexReader.ReadTotals(_db, null, directory);
        }
    }

    /// <summary>
    /// True when <paramref name="error"/> says the index itself is unusable, so only a rebuild
    /// helps. Other database errors, such as a full disk, leave the index as it was.
    /// </summary>
    /// <param name="error">An error from opening, reading or updating an index.</param>
    /// <returns>Whether to rebuild.</returns>
    public static bool NeedsRebuild(Exception error) =>
        error is InvalidDataException or SqliteException { SqliteErrorCode: DatabaseDamaged or NotADatabase };

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            _db.Dispose();
        }
    }
}
