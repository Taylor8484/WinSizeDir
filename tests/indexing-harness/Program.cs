// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FolderSize.Indexing;

namespace FolderSize.IndexingHarness;

/// <summary>
/// Phase 0B harness. Run elevated, inside the test virtual machine, against fixture volumes.
/// <code>
/// indexing-harness enumerate --root R:\fx [--provider directory|dotnet] [--sink null|count|totals] [--buffer 65536] [--no-backup] [--label text]
/// indexing-harness compare   --root R:\fx --expected out\fixture\expected.json [--no-backup] [--buffer 65536]
/// indexing-harness links     --root R:\fx
/// indexing-harness staleness --dir R:\scratch
/// indexing-harness generate  --root S:\bench --files 1000000 --dirs 40000 --manifest file.json
/// </code>
/// Every command prints JSON on the last line of its output.
/// </summary>
internal static class Program
{
    private static readonly JsonSerializerOptions _json = new() { WriteIndented = false };

    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("usage: indexing-harness enumerate|compare|links|staleness|generate --option value ...");
            return 2;
        }

        var options = new Options(args, 1);
        try
        {
            return args[0] switch
            {
                "enumerate" => Enumerate(options),
                "compare" => Compare(options),
                "links" => Links(options),
                "crosscheck" => CrossCheck(options),
                "index-build" => StorageCommands.Build(options),
                "index-compare" => StorageCommands.Compare(options),
                "index-mutate" => StorageCommands.Mutate(options),
                "journal-info" => Phase2Commands.JournalInfo(options),
                "filter-probe" => Requery.FilterProbe(options.Require("root"), options.Require("path")),
                "journal-sample" => Phase2Commands.JournalSample(options),
                "converge" => Phase2Commands.Converge(options),
                "monitor" => Phase2Commands.MonitorChild(options),
                "crash-monitor" => Phase2Commands.CrashMonitor(options),
                "gap-test" => Phase2Commands.GapTest(options),
                "reset-test" => Phase2Commands.ResetTest(options),
                "latency" => Phase2Commands.Latency(options),
                "idle" => Phase2Commands.Idle(options),
                "filecheck" => FileCheck.Run(options.Require("root")),
                "requery" => Requery.Run(options.Require("root"), options.Get("sizes", "1,10,100,1000,5000"), options.GetInt("repeats", 5)),
                "probe" => Probe.Run(options.Require("root"), options.Get("match", string.Empty)),
                "staleness" => Staleness.Run(options.Require("dir")),
                "generate" => Generate(options),
                _ => throw new ArgumentException($"Unknown command '{args[0]}'."),
            };
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine(e.Message);
            return 2;
        }
    }

    internal static void Emit(object value) => Console.WriteLine(JsonSerializer.Serialize(value, _json));

    private static string EnableBackup(bool wanted)
    {
        if (!wanted)
        {
            return "not requested";
        }

        PrivilegeResult result = Privileges.Enable(Privileges.Backup, out int error);
        return result == PrivilegeResult.Enabled ? "enabled" : string.Create(CultureInfo.InvariantCulture, $"{result} (error {error})");
    }

    private static int Enumerate(Options o)
    {
        string root = o.Require("root");
        string provider = o.Get("provider", "directory");
        string sinkName = o.Get("sink", "count");
        int buffer = o.GetInt("buffer", 64 * 1024);
        string backup = EnableBackup(!o.Flag("no-backup"));

        var result = new Dictionary<string, object>
        {
            ["command"] = "enumerate",
            ["label"] = o.Get("label", string.Empty),
            ["provider"] = provider,
            ["sink"] = sinkName,
            ["root"] = root,
            ["backupPrivilege"] = backup,
            ["utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        };

        if (provider == "dotnet")
        {
            var m = new Measurement();
            (long files, long dirs, long reparse, long bytes) = DotNetBaseline.Enumerate(root);
            result["metrics"] = m.Stop();
            result["files"] = files;
            result["directories"] = dirs;
            result["reparsePoints"] = reparse;
            result["rawFileBytes"] = bytes;
            result["entries"] = files + dirs;
            Emit(result);
            return 0;
        }

        if (provider is not ("directory" or "layout"))
        {
            throw new ArgumentException($"Unknown provider '{provider}'.");
        }

        IIndexSink sink = sinkName switch
        {
            "null" => new NullSink(),
            "count" => new CountingSink(),
            "totals" => new FolderTotalsSink(),
            _ => throw new ArgumentException($"Unknown sink '{sinkName}'."),
        };
        result["bufferBytes"] = buffer;

        long failures = 0;
        var measurement = new Measurement();
        if (provider == "layout")
        {
            uint access = Convert.ToUInt32(o.Get("access", "0x100081"), 16);
            result["volumeAccess"] = string.Create(CultureInfo.InvariantCulture, $"0x{access:X}");
            FileLayoutStats layout;
            try
            {
                layout = new FileLayoutProvider(buffer, access, o.Flag("extra")).Enumerate(root, sink, CancellationToken.None);
            }
            catch (Exception e) when (e is FileLayoutUnsupportedException or System.ComponentModel.Win32Exception)
            {
                result["metrics"] = measurement.Stop();
                result["error"] = e.Message;
                result["innerError"] = e.InnerException?.Message ?? string.Empty;
                Emit(result);
                return 4;
            }

            result["metrics"] = measurement.Stop();
            result["calls"] = layout.Calls;
            result["layoutFiles"] = layout.Files;
            result["entries"] = layout.Entries;
            result["dosAliasesSkipped"] = layout.DosAliasesSkipped;
            result["metadataSkipped"] = layout.MetadataSkipped;
            result["filesWithNamedStreams"] = layout.FilesWithNamedStreams;
            result["namedStreamBytes"] = layout.NamedStreamBytes;
            result["reparseTagLookups"] = layout.ReparseTagLookups;
            result["reparseTagFailures"] = layout.ReparseTagFailures;
            result["bufferGrowths"] = layout.BufferGrowths;
        }
        else
        {
            DirectoryProviderStats stats = new DirectoryProvider(buffer).Enumerate(root, sink, CancellationToken.None);
            result["metrics"] = measurement.Stop();
            result["directoriesEnumerated"] = stats.Directories;
            result["calls"] = stats.Calls;
            result["entries"] = stats.Entries;
            result["failures"] = stats.Failures;
            failures = stats.Failures;
        }

        if (sink is CountingSink count)
        {
            result["files"] = count.Files;
            result["directories"] = count.Directories;
            result["reparsePoints"] = count.ReparsePoints;
            result["rawFileBytes"] = count.RawFileBytes;
        }
        else if (sink is FolderTotalsSink totals)
        {
            var aggregation = Stopwatch.StartNew();
            AggregationResult r = totals.Compute();
            aggregation.Stop();
            result["aggregationMs"] = Math.Round(aggregation.Elapsed.TotalMilliseconds, 3);
            result["rootTotalLogical"] = r.Folders[0].TotalLogical;
            result["rootComplete"] = r.Folders[0].Complete;
            result["folders"] = r.Folders.Count;
            result["multiEntryFiles"] = r.MultiEntryFiles;
            result["linkDisagreements"] = r.Disagreements.Count;
            result["orphans"] = r.Orphans;
        }

        Emit(result);
        return failures == 0 ? 0 : 3;
    }

    /// <summary>Runs the chosen provider into a totals sink. The layout provider always covers the whole volume.</summary>
    private static AggregationResult Totals(string provider, string root, int buffer)
    {
        var sink = new FolderTotalsSink();
        if (provider == "layout")
        {
            new FileLayoutProvider(Math.Max(buffer, FileLayoutProvider.DefaultBufferSize)).Enumerate(root, sink, CancellationToken.None);
        }
        else
        {
            new DirectoryProvider(buffer).Enumerate(root, sink, CancellationToken.None);
        }

        return sink.Compute();
    }

    /// <summary>Gate 2 of SPEC §5.2: both providers over the whole volume, compared directory by directory.</summary>
    private static int CrossCheck(Options o)
    {
        string root = o.Require("root");
        string backup = EnableBackup(true);
        Console.WriteLine($"backup privilege: {backup}");
        AggregationResult directory = Totals("directory", root, 64 * 1024);
        AggregationResult layout = Totals("layout", root, FileLayoutProvider.DefaultBufferSize);
        var byPath = layout.Folders.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);

        // --summary-only: for real volumes. No path or name is printed or emitted, only counts.
        bool summaryOnly = o.Flag("summary-only");
        long directDifferenceBytes = 0;
        int foldersWithDirectDifference = 0;
        int foldersWithEntryDifference = 0;
        foreach (FolderTotal d in directory.Folders)
        {
            if (byPath.TryGetValue(d.Path, out FolderTotal l2))
            {
                long diff = Math.Abs(checked(d.DirectLogical - l2.DirectLogical));
                directDifferenceBytes = checked(directDifferenceBytes + diff);
                foldersWithDirectDifference += diff != 0 ? 1 : 0;
                foldersWithEntryDifference += d.FileEntries != l2.FileEntries ? 1 : 0;
            }
        }

        int same = 0;
        var differences = new List<Dictionary<string, object>>();
        foreach (FolderTotal d in directory.Folders)
        {
            if (byPath.Remove(d.Path, out FolderTotal l) && l.TotalLogical == d.TotalLogical && l.FileEntries == d.FileEntries)
            {
                same++;
                continue;
            }

            bool found = l.Path is not null;
            if (summaryOnly)
            {
                differences.Add([]);
                continue;
            }

            differences.Add(new Dictionary<string, object>
            {
                ["path"] = d.Path,
                ["directoryProviderTotal"] = d.TotalLogical,
                ["layoutProviderTotal"] = found ? l.TotalLogical : -1,
                ["directoryProviderEntries"] = d.FileEntries,
                ["layoutProviderEntries"] = found ? l.FileEntries : -1,
            });
            Console.WriteLine($"  DIFF {(d.Path.Length == 0 ? "(root)" : d.Path)}: directory {d.TotalLogical} / {d.FileEntries} entries, layout {(found ? l.TotalLogical : -1)} / {(found ? l.FileEntries : -1)}");
        }

        int onlyInLayout = byPath.Count;
        foreach (FolderTotal l in summaryOnly ? Enumerable.Empty<FolderTotal>() : byPath.Values)
        {
            differences.Add(new Dictionary<string, object> { ["path"] = l.Path, ["onlyInLayoutProvider"] = l.TotalLogical });
            Console.WriteLine($"  ONLY IN LAYOUT {l.Path}: {l.TotalLogical}");
        }

        long disagreementBytes = 0;
        foreach (LinkDisagreement d in directory.Disagreements)
        {
            disagreementBytes = checked(disagreementBytes + (d.MaxEndOfFile - d.MinEndOfFile));
            if (summaryOnly)
            {
                continue;
            }

            Console.WriteLine($"  directory provider link disagreement {d.FileId}: {d.Entries} entries, {d.MinEndOfFile}..{d.MaxEndOfFile}");
        }

        Emit(new Dictionary<string, object>
        {
            ["command"] = "crosscheck",
            ["backupPrivilege"] = backup,
            ["directoryProviderFolders"] = directory.Folders.Count,
            ["layoutProviderFolders"] = layout.Folders.Count,
            ["identical"] = same,
            ["foldersWithDifferentTotals"] = differences.Count,
            ["foldersOnlyInLayoutProvider"] = onlyInLayout,
            ["foldersWithDifferentDirectBytes"] = foldersWithDirectDifference,
            ["foldersWithDifferentEntryCounts"] = foldersWithEntryDifference,
            ["sumOfDirectByteDifferences"] = directDifferenceBytes,
            ["directoryProviderMultiEntryFiles"] = directory.MultiEntryFiles,
            ["layoutProviderMultiEntryFiles"] = layout.MultiEntryFiles,
            ["directoryProviderDisagreementSpreadBytes"] = disagreementBytes,
            ["differences"] = summaryOnly ? (object)"omitted (--summary-only)" : differences,
            ["directoryProviderFailures"] = directory.Failures.Count,
            ["layoutProviderOrphans"] = layout.Orphans,
            ["directoryProviderLinkDisagreements"] = directory.Disagreements.Count,
            ["layoutProviderLinkDisagreements"] = layout.Disagreements.Count,
            ["directoryKinds"] = directory.KindCounts.ToDictionary(k => k.Key.ToString(), k => k.Value),
            ["layoutKinds"] = layout.KindCounts.ToDictionary(k => k.Key.ToString(), k => k.Value),
        });
        return differences.Count == 0 ? 0 : 1;
    }

    private static int Compare(Options o)
    {
        string root = o.Require("root");
        string expectedPath = o.Require("expected");
        string backup = EnableBackup(!o.Flag("no-backup"));
        Console.WriteLine($"backup privilege: {backup}");

        using JsonDocument expected = JsonDocument.Parse(File.ReadAllText(expectedPath));
        string provider = o.Get("provider", "directory");
        string subtree = o.Get("subtree", string.Empty);
        AggregationResult r = Totals(provider, root, o.GetInt("buffer", 64 * 1024));

        // With --subtree, the root of the comparison is that directory below the enumeration root.
        string Strip(string path) =>
            subtree.Length == 0 ? path
            : string.Equals(path, subtree, StringComparison.OrdinalIgnoreCase) ? string.Empty
            : path.StartsWith(subtree + "\\", StringComparison.OrdinalIgnoreCase) ? path[(subtree.Length + 1)..]
            : "\u0000outside";
        var actual = new Dictionary<string, FolderTotal>(StringComparer.Ordinal);
        foreach (FolderTotal f in r.Folders)
        {
            string key = Strip(f.Path);
            if (!key.StartsWith('\u0000'))
            {
                actual[key] = f with { Path = key };
            }
        }

        Console.WriteLine($"provider: {provider}{(subtree.Length > 0 ? $", subtree {subtree}" : string.Empty)}");

        int matched = 0;
        var mismatches = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty dir in expected.RootElement.GetProperty("directories").EnumerateObject())
        {
            seen.Add(dir.Name);
            long total = dir.Value.GetProperty("total").GetInt64();
            long fileEntries = dir.Value.GetProperty("fileEntries").GetInt64();
            string shown = dir.Name.Length == 0 ? "(root)" : dir.Name;
            if (!actual.TryGetValue(dir.Name, out FolderTotal a))
            {
                mismatches.Add($"MISSING  {shown}: expected total {total}");
                continue;
            }

            string status = a.Complete ? "complete" : "INCOMPLETE";
            if (a.TotalLogical == total && a.FileEntries == fileEntries && a.Complete)
            {
                matched++;
                Console.WriteLine($"  ok       {shown,-30} total {a.TotalLogical,12}  entries {a.FileEntries}");
            }
            else
            {
                string line = $"MISMATCH {shown}: total {a.TotalLogical} expected {total}; entries {a.FileEntries} expected {fileEntries}; {status}";
                mismatches.Add(line);
                Console.WriteLine($"  {line}");
            }
        }

        foreach (FolderTotal a in actual.Values.Where(f => !seen.Contains(f.Path)))
        {
            mismatches.Add($"UNEXPECTED {a.Path}: total {a.TotalLogical}");
        }

        foreach ((string path, int error, string detail) in r.Failures)
        {
            Console.WriteLine($"  failure  {(path.Length == 0 ? "(root)" : path)}: error {error}, {detail}");
        }

        foreach (LinkDisagreement d in r.Disagreements)
        {
            Console.WriteLine($"  link disagreement {d.FileId}: {d.Entries} entries, EndOfFile {d.MinEndOfFile}..{d.MaxEndOfFile}");
        }

        foreach (string m in mismatches.Where(m => !m.StartsWith("MISMATCH", StringComparison.Ordinal)))
        {
            Console.WriteLine($"  {m}");
        }

        Emit(new Dictionary<string, object>
        {
            ["command"] = "compare",
            ["backupPrivilege"] = backup,
            ["expectedDirectories"] = seen.Count,
            ["matched"] = matched,
            ["mismatches"] = mismatches.Count,
            ["failures"] = r.Failures.Count,
            ["multiEntryFiles"] = r.MultiEntryFiles,
            ["linkDisagreements"] = r.Disagreements.Count,
            ["orphans"] = r.Orphans,
            ["kinds"] = r.KindCounts.ToDictionary(k => k.Key.ToString(), k => k.Value),
        });
        return mismatches.Count == 0 && r.Failures.Count == 0 ? 0 : 1;
    }

    private static int Links(Options o)
    {
        string root = Path.GetFullPath(o.Require("root"));
        string backup = EnableBackup(true);
        Console.WriteLine($"backup privilege: {backup}");
        string volume = Path.GetPathRoot(root)!.TrimEnd('\\');
        string volumeRelativeRoot = root[volume.Length..];

        var collector = new LinkCollector();
        new DirectoryProvider().Enumerate(root, collector, CancellationToken.None);
        using var reader = new FileStateReader(root);

        var rows = new List<Dictionary<string, object>>();
        foreach ((FileId128 id, List<string> paths) in collector.Files)
        {
            bool interesting = paths.Count > 1 || paths[0].StartsWith("shortnames", StringComparison.Ordinal);
            if (!interesting)
            {
                continue;
            }

            var expectedNames = paths.Select(p => $"{volumeRelativeRoot}\\{p}").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (string start in paths)
            {
                var names = new List<string>();
                var t = Stopwatch.StartNew();
                bool complete = FileStateReader.TryGetLinkNames($"{root}\\{start}", names, out int error);
                t.Stop();
                names.Sort(StringComparer.OrdinalIgnoreCase);
                bool same = names.SequenceEqual(expectedNames, StringComparer.OrdinalIgnoreCase);
                rows.Add(new Dictionary<string, object>
                {
                    ["file"] = id.ToString(),
                    ["startPath"] = start,
                    ["entriesSeenByWalk"] = paths.Count,
                    ["namesReturned"] = names.Count,
                    ["complete"] = complete,
                    ["error"] = error,
                    ["matchesWalk"] = same,
                    ["names"] = names,
                    ["microseconds"] = Math.Round(t.Elapsed.TotalMicroseconds, 1),
                });
                Console.WriteLine($"  {start,-45} walk {paths.Count}  api {names.Count}  error {error}  match {same}  {t.Elapsed.TotalMicroseconds:F0} us");
            }

            // By identity, as the journal would supply it: identifier -> one path -> all names.
            var byId = new Dictionary<string, object> { ["file"] = id.ToString(), ["startPath"] = "(by file id)", ["entriesSeenByWalk"] = paths.Count };
            var timer = Stopwatch.StartNew();
            bool stateOk = reader.TryRead(id, out FileState state, out int stateError);
            bool pathOk = reader.TryGetPath(id, out string onePath, out int pathError);
            var idNames = new List<string>();
            bool idComplete = pathOk && FileStateReader.TryGetLinkNames(volume + onePath, idNames, out int idError) && idError == 0;
            timer.Stop();
            idNames.Sort(StringComparer.OrdinalIgnoreCase);
            byId["numberOfLinks"] = stateOk ? state.NumberOfLinks : -1;
            byId["stateError"] = stateError;
            byId["pathFromId"] = onePath;
            byId["pathError"] = pathError;
            byId["namesReturned"] = idNames.Count;
            byId["complete"] = idComplete;
            byId["matchesWalk"] = idNames.SequenceEqual(expectedNames, StringComparer.OrdinalIgnoreCase);
            byId["microseconds"] = Math.Round(timer.Elapsed.TotalMicroseconds, 1);
            rows.Add(byId);
            Console.WriteLine($"  {"(by file id)",-45} links {byId["numberOfLinks"]}  api {idNames.Count}  path {onePath}  match {byId["matchesWalk"]}");
        }

        Emit(new Dictionary<string, object> { ["command"] = "links", ["backupPrivilege"] = backup, ["rows"] = rows });
        return 0;
    }

    private static int Generate(Options o)
    {
        string root = Path.GetFullPath(o.Require("root"));
        int files = o.GetInt("files", 1_000_000);
        int dirs = o.GetInt("dirs", 40_000);
        string manifest = o.Require("manifest");
        WriteGuard.RequireFixtureVolume(root);
        if (Directory.Exists(root))
        {
            throw new ArgumentException($"{root} already exists.");
        }

        // Two levels: 200 top directories, each with dirs/200 subdirectories; files spread
        // round-robin over the subdirectories. Sizes are 0..1499 bytes from a fixed
        // multiplicative hash, so most files are resident and none needs data written.
        const int Tops = 200;
        int subsPerTop = Math.Max(1, dirs / Tops);
        int leafCount = Tops * subsPerTop;
        var leaves = new string[leafCount];
        for (int t = 0; t < Tops; t++)
        {
            for (int s = 0; s < subsPerTop; s++)
            {
                leaves[(t * subsPerTop) + s] = Path.Combine(root, string.Create(CultureInfo.InvariantCulture, $"t{t:D3}"), string.Create(CultureInfo.InvariantCulture, $"s{s:D4}"));
            }
        }

        var clock = Stopwatch.StartNew();
        foreach (string leaf in leaves)
        {
            Directory.CreateDirectory(leaf);
        }

        long totalBytes = 0;
        int done = 0;
        Parallel.For(0, leafCount, new ParallelOptions { MaxDegreeOfParallelism = 4 }, () => 0L, (leaf, _, local) =>
        {
            for (long i = leaf; i < files; i += leafCount)
            {
                long size = unchecked((uint)(i * 2654435761L)) % 1500;
                string path = Path.Combine(leaves[leaf], string.Create(CultureInfo.InvariantCulture, $"f{i:D7}.bin"));
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.None);
                if (size > 0)
                {
                    stream.SetLength(size);
                }

                local += size;
                int n = Interlocked.Increment(ref done);
                if (n % 100_000 == 0)
                {
                    Console.Error.WriteLine($"  {n} files, {clock.Elapsed.TotalSeconds:F0} s");
                }
            }

            return local;
        }, local => Interlocked.Add(ref totalBytes, local));

        var doc = new Dictionary<string, object>
        {
            ["command"] = "generate",
            ["root"] = root,
            ["files"] = files,
            ["directories"] = leafCount + Tops,
            ["totalLogicalBytes"] = totalBytes,
            ["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 1),
        };
        File.WriteAllText(manifest, JsonSerializer.Serialize(doc, _json));
        Emit(doc);
        return 0;
    }

    /// <summary>Remembers every path of every file entry, for the link tests.</summary>
    private sealed class LinkCollector : IIndexSink
    {
        private readonly Dictionary<FileId128, string> _dirPaths = [];

        public Dictionary<FileId128, List<string>> Files { get; } = [];

        public void OnRoot(FileId128 rootId, ulong volumeSerialNumber) => _dirPaths[rootId] = string.Empty;

        public void OnRecord(in FsRecord record)
        {
            string parent = _dirPaths[record.ParentId];
            string path = parent.Length == 0 ? new string(record.Name) : string.Concat(parent, "\\", record.Name);
            if (record.IsDirectory)
            {
                _dirPaths[record.FileId] = path;
                return;
            }

            if (!Files.TryGetValue(record.FileId, out List<string>? list))
            {
                list = [];
                Files[record.FileId] = list;
            }

            list.Add(path);
        }

        public void OnDirectoryFailure(FileId128 directoryId, ReadOnlySpan<char> relativePath, int win32Error, string detail) =>
            Console.WriteLine($"  failure {new string(relativePath)}: {win32Error} {detail}");
    }
}
