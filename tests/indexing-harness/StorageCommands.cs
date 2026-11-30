// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using FolderSize.Indexing;
using FolderSize.Storage;

namespace FolderSize.IndexingHarness;

/// <summary>
/// Phase 1 commands: build and publish an index from a provider run, compare it with the
/// fixture's known totals, and the mutation test on real files. Index databases are written
/// only under the given --dir.
/// </summary>
internal static class StorageCommands
{
    public static int Build(Options o)
    {
        string root = o.Require("root");
        string dirPath = o.Require("dir");
        string key = o.Get("key", "vol");
        string provider = o.Get("provider", "layout");
        bool verify = !o.Flag("no-verify");
        Privileges.Enable(Privileges.Backup, out _);

        var directory = new IndexDirectory(dirPath, key);
        directory.CleanUp();
        long generation = directory.NextGeneration();
        string path = directory.PathOf(generation);

        var m = new Measurement();
        var enumerate = System.Diagnostics.Stopwatch.StartNew();
        BuildResult build;
        long walAfterLoad;
        using (var builder = new IndexBuilder(path, provider))
        {
            if (provider == "layout")
            {
                new FileLayoutProvider().Enumerate(root, builder, CancellationToken.None);
            }
            else
            {
                new DirectoryProvider().Enumerate(root, builder, CancellationToken.None);
            }

            enumerate.Stop();
            walAfterLoad = FileLength(path + "-wal");
            build = builder.Finish(generation, verify);
        }

        var publish = System.Diagnostics.Stopwatch.StartNew();
        directory.Publish(generation);
        publish.Stop();
        Dictionary<string, object> metrics = m.Stop();

        Program.Emit(new Dictionary<string, object>
        {
            ["command"] = "index-build",
            ["label"] = o.Get("label", string.Empty),
            ["root"] = root,
            ["provider"] = provider,
            ["generation"] = generation,
            ["records"] = build.Records,
            ["objects"] = build.Objects,
            ["sizeConflicts"] = build.SizeConflicts,
            ["failedDirectories"] = build.FailedDirectories,
            ["orphans"] = build.Orphans,
            ["unattachedEntries"] = build.UnattachedEntries,
            ["enumerateAndLoadMs"] = Math.Round(enumerate.Elapsed.TotalMilliseconds, 1),
            ["loadMsInSink"] = Math.Round(build.LoadMs, 1),
            ["indexMs"] = Math.Round(build.IndexMs, 1),
            ["totalsMs"] = Math.Round(build.TotalsMs, 1),
            ["verifyMs"] = Math.Round(build.VerifyMs, 1),
            ["publishMs"] = Math.Round(publish.Elapsed.TotalMilliseconds, 1),
            ["databaseBytes"] = FileLength(path),
            ["walBytesAfterLoad"] = walAfterLoad,
            ["walBytesAfterPublish"] = FileLength(path + "-wal"),
            ["metrics"] = metrics,
        });
        return 0;
    }

    public static int Compare(Options o)
    {
        var directory = new IndexDirectory(o.Require("dir"), o.Get("key", "vol"));
        long generation = directory.Current() ?? throw new ArgumentException("No published index in --dir.");
        string subtree = o.Get("subtree", string.Empty);
        using JsonDocument expected = JsonDocument.Parse(File.ReadAllText(o.Require("expected")));
        using IndexStore store = IndexStore.Open(directory.PathOf(generation));
        int matched = 0;
        var problems = new List<string>();
        foreach (JsonProperty d in expected.RootElement.GetProperty("directories").EnumerateObject())
        {
            string path = subtree.Length == 0 ? d.Name : d.Name.Length == 0 ? subtree : subtree + "\\" + d.Name;
            long total = d.Value.GetProperty("total").GetInt64();
            ulong? reference = store.Resolve(path);
            Totals? t = reference is ulong r ? store.GetTotals(r) : null;
            string shown = d.Name.Length == 0 ? "(root)" : d.Name;
            if (t is not Totals tt)
            {
                problems.Add($"MISSING {shown}");
            }
            else if (tt.Logical != total || !tt.LogicalComplete)
            {
                problems.Add($"MISMATCH {shown}: stored {tt.Logical} ({(tt.LogicalComplete ? "complete" : "incomplete")}), expected {total}");
            }
            else
            {
                matched++;
            }
        }

        VerifyResult v = store.Verify();
        problems.ForEach(p => Console.WriteLine("  " + p));
        Program.Emit(new Dictionary<string, object>
        {
            ["command"] = "index-compare",
            ["generation"] = generation,
            ["matched"] = matched,
            ["problems"] = problems.Count,
            ["invariantHolds"] = v.IsConsistent,
            ["directoriesVerified"] = v.Directories,
        });
        return problems.Count == 0 && v.IsConsistent ? 0 : 1;
    }

    /// <summary>
    /// Brief step 6, mutation test: real changes under a scratch directory on a fixture
    /// volume. After each change, only the touched identities are re-queried and applied;
    /// then every stored total is compared with a fresh full build of the volume.
    /// </summary>
    public static int Mutate(Options o)
    {
        string root = o.Require("root");
        string dbDir = o.Require("dir");
        string scratch = Path.GetFullPath(o.Require("scratch"));
        WriteGuard.RequireFixtureVolume(scratch);
        if (Directory.Exists(scratch))
        {
            throw new ArgumentException($"{scratch} already exists.");
        }

        Privileges.Enable(Privileges.Backup, out _);
        var provider = new FileLayoutProvider();
        var directory = new IndexDirectory(dbDir, "mut");
        directory.CleanUp();
        long g = directory.NextGeneration();
        using (var b = new IndexBuilder(directory.PathOf(g), "layout"))
        {
            provider.Enumerate(root, b, CancellationToken.None);
            b.Finish(g);
        }

        directory.Publish(g);
        using IndexStore store = IndexStore.Open(directory.PathOf(g));

        string a = Path.Combine(scratch, "a");
        string bDir = Path.Combine(scratch, "b");
        var steps = new List<(string Name, Func<List<string>> Act)>
        {
            ("create scratch, a, b", () => { Directory.CreateDirectory(a); Directory.CreateDirectory(bDir); return [scratch, a, bDir]; }),
            ("create a\\f, 1000 bytes", () => { File.WriteAllBytes(Path.Combine(a, "f"), new byte[1000]); return [Path.Combine(a, "f")]; }),
            ("append 500 to a\\f", () => { Append(Path.Combine(a, "f"), 500); return [Path.Combine(a, "f")]; }),
            ("hard link b\\g to a\\f", () => { Link(Path.Combine(bDir, "g"), Path.Combine(a, "f")); return [Path.Combine(a, "f")]; }),
            ("hard link a\\f2 to a\\f (same directory)", () => { Link(Path.Combine(a, "f2"), Path.Combine(a, "f")); return [Path.Combine(a, "f")]; }),
            ("append 250 through b\\g", () => { Append(Path.Combine(bDir, "g"), 250); return [Path.Combine(bDir, "g")]; }),
            ("remove the name a\\f2", () => { string p = Path.Combine(a, "f2"); string r = Ref(p); File.Delete(p); return [r]; }),
            ("move a\\f to b\\moved", () => { File.Move(Path.Combine(a, "f"), Path.Combine(bDir, "moved")); return [Path.Combine(bDir, "moved")]; }),
            ("create a\\sub and a\\sub\\x, 3000 bytes", () => { Directory.CreateDirectory(Path.Combine(a, "sub")); File.WriteAllBytes(Path.Combine(a, "sub", "x"), new byte[3000]); return [Path.Combine(a, "sub"), Path.Combine(a, "sub", "x")]; }),
            ("move directory a\\sub to b\\sub", () => { Directory.Move(Path.Combine(a, "sub"), Path.Combine(bDir, "sub")); return [Path.Combine(bDir, "sub")]; }),
            ("truncate b\\sub\\x to 10", () => { using (var s = new FileStream(Path.Combine(bDir, "sub", "x"), FileMode.Open)) { s.SetLength(10); } return [Path.Combine(bDir, "sub", "x")]; }),
            ("delete b\\sub\\x and b\\sub", () => { string x = Ref(Path.Combine(bDir, "sub", "x")); string s = Ref(Path.Combine(bDir, "sub")); File.Delete(Path.Combine(bDir, "sub", "x")); Directory.Delete(Path.Combine(bDir, "sub")); return [x, s]; }),
            ("delete the file with two names (b\\g and b\\moved)", () => { string r = Ref(Path.Combine(bDir, "g")); File.Delete(Path.Combine(bDir, "g")); File.Delete(Path.Combine(bDir, "moved")); return [r]; }),
            ("delete a, b and scratch", () => { string[] r = [Ref(a), Ref(bDir), Ref(scratch)]; Directory.Delete(scratch, recursive: true); return [.. r]; }),
        };

        var rows = new List<Dictionary<string, object>>();
        bool allMatch = true;
        int step = 0;
        foreach ((string name, Func<List<string>> act) in steps)
        {
            step++;
            List<string> touched = act();
            var refs = touched.Select(t => t.StartsWith('#') ? ulong.Parse(t[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture) : FileReferences.FromFileId128(IdOf(t))).ToList();
            List<CurrentState> states = CurrentState.Read(provider, root, refs);
            ApplyResult applied = store.Apply(states, step);

            // A fresh build of the whole volume, in another key, is the reference.
            Dictionary<ulong, Totals> fresh = FreshTotals(provider, root, dbDir);
            Dictionary<ulong, Totals> stored = store.AllTotals();
            int differing = fresh.Count(p => !stored.TryGetValue(p.Key, out Totals s) || s != p.Value) + stored.Keys.Count(k => !fresh.ContainsKey(k));
            bool invariant = store.Verify().IsConsistent;
            allMatch &= differing == 0 && invariant;
            Console.WriteLine($"  {step,2} {name,-50} states {states.Count} ({states.Count(s => !s.Exists)} deleted)  ancestors updated {applied.TotalsRowsUpdated,3}  differing directories {differing}  invariant {invariant}");
            rows.Add(new Dictionary<string, object>
            {
                ["step"] = step,
                ["change"] = name,
                ["states"] = states.Count,
                ["deletedStates"] = states.Count(s => !s.Exists),
                ["totalsRowsUpdated"] = applied.TotalsRowsUpdated,
                ["unattachedLinks"] = applied.UnattachedLinks,
                ["orphanedEntries"] = applied.OrphanedEntries,
                ["directoriesDifferingFromFreshBuild"] = differing,
                ["invariantHolds"] = invariant,
            });
        }

        Program.Emit(new Dictionary<string, object> { ["command"] = "index-mutate", ["allStepsMatch"] = allMatch, ["steps"] = rows });
        return allMatch ? 0 : 1;
    }

    private static Dictionary<ulong, Totals> FreshTotals(FileLayoutProvider provider, string root, string dbDir)
    {
        var fresh = new IndexDirectory(dbDir, "fresh");
        fresh.CleanUp();
        long g = fresh.NextGeneration();
        using (var b = new IndexBuilder(fresh.PathOf(g), "layout"))
        {
            provider.Enumerate(root, b, CancellationToken.None);
            b.Finish(g, verify: false);
        }

        fresh.Publish(g);
        using IndexStore s = IndexStore.Open(fresh.PathOf(g));
        return s.AllTotals();
    }

    private static FileId128 IdOf(string path) =>
        FileStateReader.TryGetId(path, out FileId128 id, out int error) ? id : throw new IOException($"Cannot read the identity of {path}: error {error}");

    // A reference captured before the path disappears, written as "#hex" in the touched list.
    private static string Ref(string path) =>
        "#" + FileReferences.FromFileId128(IdOf(path)).ToString("X16", CultureInfo.InvariantCulture);

    private static void Append(string path, int bytes)
    {
        using var s = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        s.Write(new byte[bytes]);
    }

    private static void Link(string newName, string existing)
    {
        if (!NativeMethods.CreateHardLink(newName, existing, 0))
        {
            throw new IOException($"CreateHardLink failed: {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}");
        }
    }

    private static long FileLength(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;
}
