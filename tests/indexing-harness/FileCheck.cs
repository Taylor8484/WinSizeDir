// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using FolderSize.Indexing;

namespace FolderSize.IndexingHarness;

/// <summary>
/// Explains crosscheck differences file by file, without printing any name: for every file
/// identity whose size or reparse state differs between the two providers, it reads the
/// file record now (<c>FileStandardInfo</c> by ID) and counts the case by category. Safe for
/// real volumes: the output is counts only.
/// </summary>
internal static class FileCheck
{
    public static int Run(string volumeRoot)
    {
        Privileges.Enable(Privileges.Backup, out _);
        var directory = new PerFile();
        new DirectoryProvider().Enumerate(volumeRoot, directory, CancellationToken.None);
        var layout = new PerFile();
        new FileLayoutProvider().Enumerate(volumeRoot, layout, CancellationToken.None);
        using var reader = new FileStateReader(volumeRoot);

        var sizeCategories = new Dictionary<string, long>(StringComparer.Ordinal);
        var reparseCategories = new Dictionary<string, long>(StringComparer.Ordinal);
        long sizeDifferences = 0;
        long bytes = 0;
        void Count(Dictionary<string, long> d, string key) => d[key] = (d.TryGetValue(key, out long n) ? n : 0) + 1;

        foreach ((FileId128 id, Info l) in layout.Files)
        {
            if (!directory.Files.TryGetValue(id, out Info d))
            {
                Count(sizeCategories, "only seen by the layout provider");
                continue;
            }

            if (l.Reparse != d.Reparse)
            {
                Count(reparseCategories, string.Create(CultureInfo.InvariantCulture,
                    $"reparse attribute: directory {(d.Reparse ? "set" : "clear")}, layout {(l.Reparse ? "set" : "clear")}, tag 0x{l.Tag:X8}"));
            }

            if (l.EndOfFile == d.EndOfFile)
            {
                continue;
            }

            sizeDifferences++;
            bytes = checked(bytes + Math.Abs(l.EndOfFile - d.EndOfFile));
            string now = reader.TryRead(id, out FileState state, out int error)
                ? state.EndOfFile == l.EndOfFile ? "file record now = layout value"
                    : state.EndOfFile == d.EndOfFile ? "file record now = directory value"
                    : "file record now = neither (changed since)"
                : string.Create(CultureInfo.InvariantCulture, $"file record unreadable (error {error})");
            string links = d.Entries > 1 || l.Entries > 1 ? "multi-link" : "single-link";
            string tag = l.Reparse ? string.Create(CultureInfo.InvariantCulture, $"tag 0x{l.Tag:X8}") : "no reparse point";
            Count(sizeCategories, $"{now}; {links}; {tag}; directory {(d.EndOfFile < l.EndOfFile ? "smaller" : "larger")}");
        }

        foreach (FileId128 id in directory.Files.Keys.Where(k => !layout.Files.ContainsKey(k)))
        {
            Count(sizeCategories, "only seen by the directory provider");
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"files: directory {directory.Files.Count}, layout {layout.Files.Count}; size differences {sizeDifferences} ({bytes} bytes)"));
        foreach ((string k, long n) in sizeCategories.OrderByDescending(p => p.Value))
        {
            Console.WriteLine($"  size   {n,7}  {k}");
        }

        foreach ((string k, long n) in reparseCategories.OrderByDescending(p => p.Value))
        {
            Console.WriteLine($"  reparse {n,6}  {k}");
        }

        Program.Emit(new Dictionary<string, object>
        {
            ["command"] = "filecheck",
            ["volume"] = volumeRoot,
            ["directoryFiles"] = directory.Files.Count,
            ["layoutFiles"] = layout.Files.Count,
            ["sizeDifferences"] = sizeDifferences,
            ["sizeDifferenceBytes"] = bytes,
            ["sizeCategories"] = sizeCategories,
            ["reparseCategories"] = reparseCategories,
        });
        return 0;
    }

    private readonly record struct Info(long EndOfFile, bool Reparse, uint Tag, int Entries);

    private sealed class PerFile : IIndexSink
    {
        public Dictionary<FileId128, Info> Files { get; } = [];

        public void OnRoot(FileId128 rootId, ulong volumeSerialNumber)
        {
        }

        public void OnRecord(in FsRecord record)
        {
            if (record.IsDirectory)
            {
                return;
            }

            // The first entry's size stands for the file; Entries counts its names.
            Files[record.FileId] = Files.TryGetValue(record.FileId, out Info i)
                ? i with { Entries = i.Entries + 1 }
                : new Info(record.EndOfFile, record.IsReparsePoint, record.ReparseTag, 1);
        }

        public void OnDirectoryFailure(FileId128 directoryId, ReadOnlySpan<char> relativePath, int win32Error, string detail)
        {
        }
    }
}
