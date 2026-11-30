// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using FolderSize.Indexing;

namespace FolderSize.IndexingHarness;

/// <summary>
/// Step 7 of the brief: do directory-entry sizes lag behind the file record for hard-linked
/// and open files? Builds a small scratch tree on a fixture volume, changes files through
/// different names and handles, and after each step compares the size in every directory
/// entry (<c>FileIdExtdDirectoryInfo</c>) with the size in the file record
/// (<c>FileStandardInfo</c> through <c>OpenFileById</c>).
/// </summary>
internal static partial class Staleness
{
    public static int Run(string parent)
    {
        WriteGuard.RequireFixtureVolume(parent);
        string backup = Privileges.Enable(Privileges.Backup, out _) == PrivilegeResult.Enabled ? "enabled" : "not enabled";
        string run = Path.Combine(parent, string.Create(CultureInfo.InvariantCulture, $"stale-{DateTime.UtcNow:yyyyMMddHHmmss}"));
        string a = Path.Combine(run, "a");
        string b = Path.Combine(run, "b");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        string f = Path.Combine(a, "f.bin");
        string g = Path.Combine(b, "g.bin");
        string h = Path.Combine(a, "h.bin");

        var rows = new List<Dictionary<string, object>>();
        void Observe(string step) => rows.AddRange(Snapshot(run, step));

        Append(f, 1000);
        if (!CreateHardLink(g, f, 0))
        {
            throw new IOException($"CreateHardLink failed: {Marshal.GetLastPInvokeError()}");
        }

        Observe("1 created f (1000 bytes, closed), then linked g");

        Append(f, 500);
        Observe("2 appended 500 through f, closed");

        Append(g, 250);
        Observe("3 appended 250 through g, closed");

        using (var open = new FileStream(f, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            open.Write(new byte[2000]);
            open.Flush(flushToDisk: true);
            Observe("4 appended 2000 through f, flushed, handle still open");
        }

        Observe("5 that handle closed");
        Thread.Sleep(2000);
        Observe("6 two seconds later");

        using (var trunc = new FileStream(g, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            trunc.SetLength(10);
        }

        Observe("7 truncated to 10 through g, closed");

        using (var single = new FileStream(h, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            single.Write(new byte[3000]);
            single.Flush(flushToDisk: true);
            Observe("8 new single-link h, 3000 bytes written, handle open");
        }

        Observe("9 h closed");

        Program.Emit(new Dictionary<string, object> { ["command"] = "staleness", ["scratch"] = run, ["backupPrivilege"] = backup, ["rows"] = rows });
        return 0;
    }

    private static void Append(string path, int bytes)
    {
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        stream.Write(new byte[bytes]);
    }

    private static List<Dictionary<string, object>> Snapshot(string run, string step)
    {
        var collector = new EntryCollector();
        new DirectoryProvider().Enumerate(run, collector, CancellationToken.None);
        using var reader = new FileStateReader(run);
        var rows = new List<Dictionary<string, object>>();
        foreach ((string path, FileId128 id, long eof) in collector.Entries)
        {
            bool ok = reader.TryRead(id, out FileState state, out int error);
            rows.Add(new Dictionary<string, object>
            {
                ["step"] = step,
                ["entry"] = path,
                ["directoryEntryEndOfFile"] = eof,
                ["fileRecordEndOfFile"] = ok ? state.EndOfFile : -1,
                ["links"] = ok ? state.NumberOfLinks : 0,
                ["stale"] = ok && eof != state.EndOfFile,
                ["error"] = error,
            });
            Console.WriteLine($"  {step,-58} {path,-8} entry {eof,6}  record {(ok ? state.EndOfFile : -1),6}  {(ok && eof != state.EndOfFile ? "STALE" : "same")}");
        }

        return rows;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);

    private sealed class EntryCollector : IIndexSink
    {
        private readonly Dictionary<FileId128, string> _dirs = [];

        public List<(string Path, FileId128 Id, long EndOfFile)> Entries { get; } = [];

        public void OnRoot(FileId128 rootId, ulong volumeSerialNumber) => _dirs[rootId] = string.Empty;

        public void OnRecord(in FsRecord record)
        {
            string parent = _dirs[record.ParentId];
            string path = parent.Length == 0 ? new string(record.Name) : string.Concat(parent, "\\", record.Name);
            if (record.IsDirectory)
            {
                _dirs[record.FileId] = path;
            }
            else
            {
                Entries.Add((path, record.FileId, record.EndOfFile));
            }
        }

        public void OnDirectoryFailure(FileId128 directoryId, ReadOnlySpan<char> relativePath, int win32Error, string detail) =>
            throw new IOException($"Scratch directory {new string(relativePath)} failed: {win32Error} {detail}");
    }
}
