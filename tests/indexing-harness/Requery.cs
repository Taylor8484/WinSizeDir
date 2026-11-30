// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using FolderSize.Indexing;
using FolderSize.Storage;

namespace FolderSize.IndexingHarness;

/// <summary>
/// Re-query by file reference with the file layout filter. Two questions from the assessment:
/// does it return the complete link set of a file, and how fast is it for a few thousand
/// scattered files?
/// </summary>
internal static class Requery
{
    public static int Run(string volumeRoot, string sizes, int repeats)
    {
        Privileges.Enable(Privileges.Backup, out _);
        var provider = new FileLayoutProvider();

        // Every file reference and name count on the volume, from one full enumeration.
        var all = new NameCounter();
        provider.Enumerate(volumeRoot, all, CancellationToken.None);
        var files = all.Names.Keys.OrderBy(r => r).ToArray();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"volume {volumeRoot}: {files.Length} files"));

        // Completeness: every file with more than one name, re-read on its own.
        var linkRows = new List<Dictionary<string, object>>();
        foreach (ulong reference in all.Names.Where(p => p.Value.Count > 1).Select(p => p.Key).Take(50))
        {
            var one = new NameCounter();
            FileLayoutStats s = provider.Requery(volumeRoot, [reference], one, CancellationToken.None);
            int returned = one.Names.TryGetValue(reference, out List<(ulong, string)>? names) ? names.Count : 0;
            bool same = names is not null && names.Select(n => (n.Item1, n.Item2)).OrderBy(n => n.Item2, StringComparer.Ordinal)
                .SequenceEqual(all.Names[reference].OrderBy(n => n.Item2, StringComparer.Ordinal));
            linkRows.Add(new Dictionary<string, object>
            {
                ["file"] = string.Create(CultureInfo.InvariantCulture, $"{reference:X16}"),
                ["namesInFullScan"] = all.Names[reference].Count,
                ["namesReturned"] = returned,
                ["filesReturned"] = s.Files,
                ["sameNamesAndParents"] = same,
            });
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {reference:X16}: full scan {all.Names[reference].Count} names, requery {returned} names, files returned {s.Files}, same {same}"));
        }

        // Speed: N files spread evenly over the volume's file references, warm, repeated.
        var timingRows = new List<Dictionary<string, object>>();
        foreach (int n in sizes.Split(',').Select(t => int.Parse(t, CultureInfo.InvariantCulture)).Where(n => n <= files.Length))
        {
            ulong[] chosen = Enumerable.Range(0, n).Select(i => files[(int)((long)i * files.Length / n)]).ToArray();
            var times = new List<double>();
            long returnedFiles = 0;
            for (int r = 0; r < repeats; r++)
            {
                var sink = new NameCounter();
                var t = Stopwatch.StartNew();
                FileLayoutStats s = provider.Requery(volumeRoot, chosen, sink, CancellationToken.None);
                t.Stop();
                times.Add(t.Elapsed.TotalMilliseconds);
                returnedFiles = s.Files;
            }

            times.Sort();
            double median = times[times.Count / 2];
            timingRows.Add(new Dictionary<string, object>
            {
                ["files"] = n,
                ["filesReturned"] = returnedFiles,
                ["repeats"] = repeats,
                ["medianMs"] = Math.Round(median, 3),
                ["minMs"] = Math.Round(times[0], 3),
                ["maxMs"] = Math.Round(times[^1], 3),
                ["medianMicrosecondsPerFile"] = Math.Round(median * 1000 / n, 2),
            });
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {n,6} files: returned {returnedFiles}, median {median:F2} ms ({median * 1000 / n:F1} us per file), min {times[0]:F2}, max {times[^1]:F2}"));
        }

        Program.Emit(new Dictionary<string, object>
        {
            ["command"] = "requery",
            ["volume"] = volumeRoot,
            ["files"] = files.Length,
            ["linkSets"] = linkRows,
            ["timings"] = timingRows,
        });
        return linkRows.All(r => (bool)r["sameNamesAndParents"]) && timingRows.All(r => (long)r["filesReturned"] == (int)r["files"]) ? 0 : 1;
    }

    /// <summary>
    /// Does the file-reference filter match the full reference or the record number only?
    /// Re-queries one file by its real reference, then by its real reference plus a made-up
    /// one with the same record number and another sequence number, and counts the entries.
    /// </summary>
    public static int FilterProbe(string volumeRoot, string path)
    {
        Privileges.Enable(Privileges.Backup, out _);
        if (!FileStateReader.TryGetId(path, out FileId128 id, out int error))
        {
            throw new System.IO.IOException($"Cannot read the identity of the probe file: error {error}");
        }

        ulong real = id.Low;
        ulong otherSequence = real ^ (1UL << 48);
        var provider = new FileLayoutProvider();
        var results = new Dictionary<string, object> { ["command"] = "filter-probe", ["reference"] = real.ToString("X16", CultureInfo.InvariantCulture) };
        foreach ((string label, ulong[] refs) in new[] { ("real only", new[] { real }), ("other sequence only", new[] { otherSequence }), ("real and other sequence", new[] { real, otherSequence }) })
        {
            var sink = new NameCounter();
            FileLayoutStats s = provider.Requery(volumeRoot, refs.OrderBy(r => r).ToArray(), sink, CancellationToken.None);
            int names = sink.Names.Values.Sum(v => v.Count);
            Console.WriteLine($"  {label,-26} files returned {s.Files}, names delivered {names}");
            results[label] = new Dictionary<string, object> { ["filesReturned"] = s.Files, ["namesDelivered"] = names };
        }

        // Range order: live files with different sequence numbers, requested in full-reference
        // order (sequence in the high bits) and in record-number order. Every requested file
        // exists, so every one should come back.
        var all = new NameCounter();
        provider.Enumerate(volumeRoot, all, CancellationToken.None);
        var live = all.Names.Keys.Where(r => (r & FileReferences.RecordNumberMask) >= 16).ToList();
        var bySequence = live.GroupBy(r => r >> 48).OrderByDescending(g => g.Count()).Take(4).SelectMany(g => g.Take(250)).ToList();
        Console.WriteLine($"  live files {live.Count}; sample {bySequence.Count} across sequence numbers {string.Join(", ", bySequence.Select(r => r >> 48).Distinct().OrderBy(x => x))}");
        foreach ((string label, ulong[] order) in new[]
        {
            ("full-reference order", bySequence.OrderBy(r => r).ToArray()),
            ("record-number order", bySequence.OrderBy(r => r & FileReferences.RecordNumberMask).ToArray()),
        })
        {
            var sink = new NameCounter();
            provider.Requery(volumeRoot, order, sink, CancellationToken.None);
            int found = order.Count(r => sink.Names.ContainsKey(r));
            Console.WriteLine($"  {label,-22} requested {order.Length}, returned {found}, missing {order.Length - found}");
            results[label] = new Dictionary<string, object> { ["requested"] = order.Length, ["returned"] = found };
        }

        Program.Emit(results);
        return 0;
    }

    /// <summary>Names and parents per file reference, for non-directory entries.</summary>
    private sealed class NameCounter : IIndexSink
    {
        public Dictionary<ulong, List<(ulong Parent, string Name)>> Names { get; } = [];

        public void OnRoot(FileId128 rootId, ulong volumeSerialNumber)
        {
        }

        public void OnRecord(in FsRecord record)
        {
            if (record.IsDirectory)
            {
                return;
            }

            if (!Names.TryGetValue(record.FileId.Low, out List<(ulong, string)>? list))
            {
                list = [];
                Names[record.FileId.Low] = list;
            }

            list.Add((record.ParentId.Low, new string(record.Name)));
        }

        public void OnDirectoryFailure(FileId128 directoryId, ReadOnlySpan<char> relativePath, int win32Error, string detail)
        {
        }
    }
}
