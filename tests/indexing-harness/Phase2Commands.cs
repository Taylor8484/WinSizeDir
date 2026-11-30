// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FolderSize.Indexing;
using FolderSize.Storage;

namespace FolderSize.IndexingHarness;

/// <summary>Phase 2 commands: journal-driven updates, convergence under churn, crash, gap, reset, latency and idle runs.</summary>
internal static class Phase2Commands
{
    private const string Key = "vol";

    public static int JournalInfo(Options o)
    {
        using var journal = new UsnJournal(o.Require("root"));
        UsnJournalInfo i = journal.Query();
        Program.Emit(new Dictionary<string, object>
        {
            ["command"] = "journal-info",
            ["journalId"] = i.JournalId.ToString("X16", CultureInfo.InvariantCulture),
            ["firstUsn"] = i.FirstUsn,
            ["nextUsn"] = i.NextUsn,
            ["lowestValidUsn"] = i.LowestValidUsn,
            ["maximumSize"] = i.MaximumSize,
            ["allocationDelta"] = i.AllocationDelta,
        });
        return 0;
    }

    /// <summary>Brief step 8a and 8b: churn during the initial build and during monitoring, then quiesce and compare with a fresh build.</summary>
    public static int Converge(Options o)
    {
        string root = o.Require("root");
        string dbDir = o.Require("dir");
        string scratch = o.Require("scratch");
        int seed = o.GetInt("seed", 1);
        int monitorSeconds = o.GetInt("monitor-seconds", 20);
        int pauseMs = o.GetInt("pause-ms", 1);
        Privileges.Enable(Privileges.Backup, out _);
        MonitorOptions options = OptionsFor(root, dbDir);
        var directory = new IndexDirectory(dbDir, Key);

        var churn = new Churn(scratch, seed);
        churn.Start();
        using var stopChurn = new CancellationTokenSource();
        Task churnTask = Task.Run(() => churn.Run(int.MaxValue, stopChurn.Token, TimeSpan.FromMilliseconds(1)));

        var clock = Stopwatch.StartNew();
        ReconciledBuild build = Reconciler.BuildAndPublish(root, directory, options);
        double buildSeconds = clock.Elapsed.TotalSeconds;

        long batches = 0;
        long identities = 0;
        using (IndexStore store = IndexStore.Open(directory.PathOf(directory.Current()!.Value)))
        using (var monitor = new JournalMonitor(root, store, new FileLayoutProvider(), options))
        {
            monitor.BatchApplied += (_, b) => { batches++; identities += b.Identities; };
            using var stopMonitor = new CancellationTokenSource();
            Task monitorTask = Task.Run(() => monitor.Run(stopMonitor.Token));
            Thread.Sleep(TimeSpan.FromSeconds(monitorSeconds));
            stopChurn.Cancel();
            churnTask.Wait();
            Thread.Sleep(TimeSpan.FromSeconds(2)); // Let the last closes reach the journal.
            stopMonitor.Cancel();
            monitorTask.Wait();
            Quiesce(monitor, store);
        }

        (int differing, int directories, long pending) = CompareWithFresh(root, dbDir, options);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  seed {seed}: build {buildSeconds:F1} s ({build.Attempts} attempt(s), {build.Passes} pass(es), {build.IdentitiesReconciled} reconciled), monitoring {batches} batches / {identities} identities, churn {churn.Counts.Values.Sum()} ops ({churn.Failures} failed); {directories} directories, {differing} differing from a fresh build, {pending} pending"));
        Program.Emit(new Dictionary<string, object>
        {
            ["command"] = "converge",
            ["seed"] = seed,
            ["buildAttempts"] = build.Attempts,
            ["buildPasses"] = build.Passes,
            ["identitiesReconciledDuringBuild"] = build.IdentitiesReconciled,
            ["monitorBatches"] = batches,
            ["monitorIdentities"] = identities,
            ["churnOperations"] = churn.Counts,
            ["churnFailures"] = churn.Failures,
            ["directories"] = directories,
            ["differingDirectories"] = differing,
            ["pendingAfterQuiesce"] = pending,
            ["duplicateNamesInRequeries"] = CurrentState.TotalDuplicateNames,
        });
        return differing == 0 && pending == 0 ? 0 : 1;
    }

    /// <summary>Child of <see cref="CrashMonitor"/>: monitors until killed.</summary>
    public static int MonitorChild(Options o)
    {
        string root = o.Require("root");
        string dbDir = o.Require("dir");
        Privileges.Enable(Privileges.Backup, out _);
        var directory = new IndexDirectory(dbDir, Key);
        using IndexStore store = IndexStore.Open(directory.PathOf(directory.Current()!.Value));
        using var monitor = new JournalMonitor(root, store, new FileLayoutProvider(), OptionsFor(root, dbDir));
        monitor.CheckJournal();
        Console.WriteLine("ready");
        Console.Out.Flush();
        monitor.Run(CancellationToken.None);
        return 0;
    }

    /// <summary>Brief step 8, crash: the monitor is killed at random moments during churn, then restarted; after quiescing the index must equal a fresh build.</summary>
    public static int CrashMonitor(Options o)
    {
        string root = o.Require("root");
        string dbDir = o.Require("dir");
        string scratch = o.Require("scratch");
        int kills = o.GetInt("kills", 30);
        int seed = o.GetInt("seed", 7);
        Privileges.Enable(Privileges.Backup, out _);
        MonitorOptions options = OptionsFor(root, dbDir);
        var directory = new IndexDirectory(dbDir, Key);
        Reconciler.BuildAndPublish(root, directory, options);

        var churn = new Churn(scratch, seed);
        churn.Start();
        using var stopChurn = new CancellationTokenSource();
        Task churnTask = Task.Run(() => churn.Run(int.MaxValue, stopChurn.Token, TimeSpan.FromMilliseconds(2)));
        var random = new Random(seed);
        var checkpoints = new List<long>();
        for (int k = 0; k < kills; k++)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string a in new[] { "monitor", "--root", root, "--dir", dbDir })
            {
                start.ArgumentList.Add(a);
            }

            using Process child = Process.Start(start)!;
            Task<string?> ready = child.StandardOutput.ReadLineAsync();
            if (!ready.Wait(TimeSpan.FromSeconds(60)) || ready.Result != "ready")
            {
                child.Kill();
                throw new InvalidOperationException($"The monitor did not start: {child.StandardError.ReadToEnd()}");
            }

            Thread.Sleep(random.Next(100, 1500));
            child.Kill();
            child.WaitForExit();
            using IndexStore check = IndexStore.Open(directory.PathOf(directory.Current()!.Value));
            if (!check.Verify().IsConsistent)
            {
                throw new InvalidOperationException($"The invariant does not hold after kill {k + 1}.");
            }

            checkpoints.Add(check.Checkpoint);
        }

        stopChurn.Cancel();
        churnTask.Wait();
        Thread.Sleep(TimeSpan.FromSeconds(2));
        using (IndexStore store = IndexStore.Open(directory.PathOf(directory.Current()!.Value)))
        using (var monitor = new JournalMonitor(root, store, new FileLayoutProvider(), options))
        {
            Quiesce(monitor, store);
        }

        (int differing, int directories, long pending) = CompareWithFresh(root, dbDir, options);
        int advanced = checkpoints.Zip(checkpoints.Skip(1), (a, b) => b > a ? 1 : 0).Sum();
        Console.WriteLine($"  {kills} kills; checkpoint advanced between {advanced} consecutive kills; invariant held after every kill; churn {churn.Counts.Values.Sum()} ops; {directories} directories, {differing} differing from a fresh build, {pending} pending");
        Program.Emit(new Dictionary<string, object>
        {
            ["command"] = "crash-monitor",
            ["kills"] = kills,
            ["checkpointAdvancedBetweenKills"] = advanced,
            ["churnOperations"] = churn.Counts.Values.Sum(),
            ["directories"] = directories,
            ["differingDirectories"] = differing,
            ["pendingAfterQuiesce"] = pending,
        });
        return differing == 0 && pending == 0 ? 0 : 1;
    }

    /// <summary>Brief step 8, gap: wrap a tiny journal while the monitor is stopped; the gap must be detected and the index rebuilt.</summary>
    public static int GapTest(Options o)
    {
        string root = o.Require("root");
        string dbDir = o.Require("dir");
        string scratch = o.Require("scratch");
        Privileges.Enable(Privileges.Backup, out _);
        MonitorOptions options = OptionsFor(root, dbDir);
        var directory = new IndexDirectory(dbDir, Key);
        Reconciler.BuildAndPublish(root, directory, options);
        long cursor;
        using (IndexStore s = IndexStore.Open(directory.PathOf(directory.Current()!.Value)))
        {
            cursor = s.Checkpoint;
        }

        // Create and delete one small file repeatedly: every pair writes journal records but
        // leaves nothing behind, so the volume cannot fill. Stop once the journal's oldest
        // record is past the index's cursor (the larger of FirstUsn and LowestValidUsn).
        WriteGuard.RequireFixtureVolume(scratch);
        Directory.CreateDirectory(scratch);
        string probe = Path.Combine(scratch, "wrap.bin");
        long operations = 0;
        UsnJournalInfo info;
        using (var journal = new UsnJournal(root))
        {
            do
            {
                for (int i = 0; i < 500; i++)
                {
                    File.WriteAllBytes(probe, new byte[64]);
                    File.Delete(probe);
                }

                operations += 1000;
                info = journal.Query();
            }
            while (Math.Max(info.FirstUsn, info.LowestValidUsn) <= cursor && operations < 2_000_000);
        }

        string detected = "none";
        using (IndexStore store = IndexStore.Open(directory.PathOf(directory.Current()!.Value)))
        using (var monitor = new JournalMonitor(root, store, new FileLayoutProvider(), options))
        {
            try
            {
                monitor.CheckJournal();
            }
            catch (JournalException e)
            {
                detected = e.Problem.ToString();
            }
        }

        ReconciledBuild rebuild = Reconciler.BuildAndPublish(root, directory, options);
        (int differing, int directories, long pending) = CompareWithFresh(root, dbDir, options);
        Console.WriteLine($"  cursor {cursor}; after {operations} operations the oldest record is {Math.Max(info.FirstUsn, info.LowestValidUsn)}; monitor start detected: {detected}; rebuild generation {rebuild.Generation}: {differing} of {directories} directories differ from a fresh build");
        Program.Emit(new Dictionary<string, object>
        {
            ["command"] = "gap-test",
            ["cursor"] = cursor,
            ["oldestRecordAfterChurn"] = Math.Max(info.FirstUsn, info.LowestValidUsn),
            ["operations"] = operations,
            ["detected"] = detected,
            ["differingAfterRebuild"] = differing,
            ["pendingAfterRebuild"] = pending,
        });
        return detected == nameof(JournalProblem.EntriesDeleted) && differing == 0 ? 0 : 1;
    }

    /// <summary>Brief step 8, reset: delete and recreate the journal while stopped; the new identity must be detected and the index rebuilt.</summary>
    public static int ResetTest(Options o)
    {
        string root = o.Require("root");
        string dbDir = o.Require("dir");
        WriteGuard.RequireFixtureVolume(root);
        Privileges.Enable(Privileges.Backup, out _);
        MonitorOptions options = OptionsFor(root, dbDir);
        var directory = new IndexDirectory(dbDir, Key);
        Reconciler.BuildAndPublish(root, directory, options);

        // Test tooling only, on a fixture volume (maintainer decision, 2026-11-29).
        string volume = root[..2];
        RunFsutil("usn", "deletejournal", "/d", volume);
        WaitUntilNoJournal(root);
        RunFsutil("usn", "createjournal", volume, "m=33554432", "a=4194304");

        string detected = "none";
        using (IndexStore store = IndexStore.Open(directory.PathOf(directory.Current()!.Value)))
        using (var monitor = new JournalMonitor(root, store, new FileLayoutProvider(), options))
        {
            try
            {
                monitor.CheckJournal();
            }
            catch (JournalException e)
            {
                detected = e.Problem.ToString();
            }
        }

        Reconciler.BuildAndPublish(root, directory, options);
        (int differing, int directories, long pending) = CompareWithFresh(root, dbDir, options);
        Console.WriteLine($"  after deleting and recreating the journal, monitor start detected: {detected}; rebuild: {differing} of {directories} directories differ from a fresh build");
        Program.Emit(new Dictionary<string, object> { ["command"] = "reset-test", ["detected"] = detected, ["differingAfterRebuild"] = differing, ["pendingAfterRebuild"] = pending });
        return detected == nameof(JournalProblem.Reset) && differing == 0 ? 0 : 1;
    }

    /// <summary>Brief step 9: time from a file's close to the commit of the batch that applied it.</summary>
    public static int Latency(Options o)
    {
        string root = o.Require("root");
        string dbDir = o.Require("dir");
        string scratch = o.Require("scratch");
        int files = o.GetInt("files", 200);
        int intervalMs = o.GetInt("interval-ms", 50);
        WriteGuard.RequireFixtureVolume(scratch);
        Privileges.Enable(Privileges.Backup, out _);
        MonitorOptions options = OptionsFor(root, dbDir);
        var directory = new IndexDirectory(dbDir, Key);
        Reconciler.BuildAndPublish(root, directory, options);
        Directory.CreateDirectory(scratch);

        var closed = new ConcurrentDictionary<ulong, long>();
        var applied = new ConcurrentDictionary<ulong, long>();
        using IndexStore store = IndexStore.Open(directory.PathOf(directory.Current()!.Value));
        using var monitor = new JournalMonitor(root, store, new FileLayoutProvider(), options);
        monitor.BatchApplied += (_, b) =>
        {
            long now = Stopwatch.GetTimestamp();
            foreach (ulong r in b.AppliedReferences)
            {
                applied.TryAdd(r, now);
            }
        };
        using var stop = new CancellationTokenSource();
        Task run = Task.Run(() => monitor.Run(stop.Token));
        Thread.Sleep(1000);
        for (int i = 0; i < files; i++)
        {
            string path = Path.Combine(scratch, "lat" + i.ToString(CultureInfo.InvariantCulture));
            File.WriteAllBytes(path, new byte[1000]);
            long t = Stopwatch.GetTimestamp();
            FileStateReader.TryGetId(path, out FileId128 id, out _);
            closed[id.Low] = t;
            Thread.Sleep(intervalMs);
        }

        var deadline = Stopwatch.StartNew();
        while (closed.Keys.Any(k => !applied.ContainsKey(k)) && deadline.Elapsed < TimeSpan.FromSeconds(30))
        {
            Thread.Sleep(100);
        }

        stop.Cancel();
        run.Wait();
        double[] ms = closed.Where(p => applied.ContainsKey(p.Key)).Select(p => Stopwatch.GetElapsedTime(p.Value, applied[p.Key]).TotalMilliseconds).OrderBy(x => x).ToArray();
        double P(double q) => ms.Length == 0 ? double.NaN : ms[Math.Min(ms.Length - 1, (int)(q * ms.Length))];
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {ms.Length} of {files} files applied; close-to-commit latency ms: min {P(0):F0}, p50 {P(0.5):F0}, p95 {P(0.95):F0}, p99 {P(0.99):F0}, max {(ms.Length > 0 ? ms[^1] : double.NaN):F0}"));
        Program.Emit(new Dictionary<string, object>
        {
            ["command"] = "latency",
            ["files"] = files,
            ["intervalMs"] = intervalMs,
            ["applied"] = ms.Length,
            ["latencyMs"] = new Dictionary<string, double> { ["min"] = P(0), ["p50"] = P(0.5), ["p95"] = P(0.95), ["p99"] = P(0.99), ["max"] = ms.Length > 0 ? ms[^1] : double.NaN },
        });
        return ms.Length == files ? 0 : 1;
    }

    /// <summary>Brief step 9: process CPU while the monitor waits on an idle journal; and step 8, self-exclusion when the index lives on the volume.</summary>
    public static int Idle(Options o)
    {
        string root = o.Require("root");
        string dbDir = o.Require("dir");
        int seconds = o.GetInt("seconds", 60);
        Privileges.Enable(Privileges.Backup, out _);
        MonitorOptions options = OptionsFor(root, dbDir);
        var directory = new IndexDirectory(dbDir, Key);
        Reconciler.BuildAndPublish(root, directory, options);
        long batches = 0;
        long identities = 0;
        long skipped = 0;
        using IndexStore store = IndexStore.Open(directory.PathOf(directory.Current()!.Value));
        using var monitor = new JournalMonitor(root, store, new FileLayoutProvider(), options);
        monitor.BatchApplied += (_, b) => { batches++; identities += b.Identities; skipped += b.Skipped; };
        using var stop = new CancellationTokenSource();
        Task run = Task.Run(() => monitor.Run(stop.Token));
        Thread.Sleep(3000); // Let the replay of the last reconciliation pass settle.
        long batchesBefore = batches;
        long identitiesBefore = identities;
        using Process self = Process.GetCurrentProcess();
        TimeSpan cpu0 = self.TotalProcessorTime;
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        self.Refresh();
        TimeSpan cpu = self.TotalProcessorTime - cpu0;
        stop.Cancel();
        run.Wait();
        bool onVolume = options.ExcludedDirectories.Count > 0;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  index on the monitored volume: {onVolume}; over {seconds} s idle: {batches - batchesBefore} batches, {identities - identitiesBefore} identities re-queried, {skipped} records skipped as excluded; process CPU {cpu.TotalMilliseconds:F0} ms ({cpu.TotalMilliseconds / (seconds * 10.0):F3} % of one core)"));
        Program.Emit(new Dictionary<string, object>
        {
            ["command"] = "idle",
            ["indexOnMonitoredVolume"] = onVolume,
            ["seconds"] = seconds,
            ["batchesWhileIdle"] = batches - batchesBefore,
            ["identitiesWhileIdle"] = identities - identitiesBefore,
            ["recordsSkippedAsExcluded"] = skipped,
            ["cpuMs"] = Math.Round(cpu.TotalMilliseconds, 1),
        });
        return identities - identitiesBefore == 0 ? 0 : 1;
    }

    /// <summary>Brief step 9: a real-world sample of the guest's own journal. Counts and rates only; no name is printed or stored.</summary>
    public static int JournalSample(Options o)
    {
        string root = o.Require("root");
        int seconds = o.GetInt("seconds", 60);
        using var journal = new UsnJournal(root);
        UsnJournalInfo info = journal.Query();
        var counter = new SampleCounter();
        long cursor = info.NextUsn;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            UsnParseResult r = journal.Read(info.JournalId, cursor, wait: false, counter)!.Value;
            cursor = r.NextUsn;
            Thread.Sleep(250);
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  {seconds} s on {root}: {counter.Records} records ({counter.Records / (double)seconds:F1}/s), {counter.Identities.Count} distinct identities, {counter.Closes} close records"));
        Program.Emit(new Dictionary<string, object>
        {
            ["command"] = "journal-sample",
            ["seconds"] = seconds,
            ["records"] = counter.Records,
            ["distinctIdentities"] = counter.Identities.Count,
            ["closeRecords"] = counter.Closes,
            ["reasonCounts"] = counter.Reasons.ToDictionary(p => p.Key.ToString("X8", CultureInfo.InvariantCulture), p => p.Value),
        });
        return 0;
    }

    private static MonitorOptions OptionsFor(string root, string dbDir)
    {
        var excluded = new HashSet<ulong>();
        Directory.CreateDirectory(dbDir);
        if (string.Equals(Path.GetPathRoot(Path.GetFullPath(dbDir)), root, StringComparison.OrdinalIgnoreCase)
            && FileStateReader.TryGetId(Path.GetFullPath(dbDir), out FileId128 id, out _))
        {
            excluded.Add(id.Low);
        }

        return new MonitorOptions { ExcludedDirectories = excluded };
    }

    /// <summary>Catches up with the journal and retries pending identities until none is left or 60 s pass.</summary>
    private static void Quiesce(JournalMonitor monitor, IndexStore store)
    {
        var deadline = Stopwatch.StartNew();
        do
        {
            monitor.CatchUp(null, CancellationToken.None);
            if (store.PendingCount == 0)
            {
                monitor.CatchUp(null, CancellationToken.None);
                if (store.PendingCount == 0)
                {
                    return;
                }
            }

            Thread.Sleep(500);
        }
        while (deadline.Elapsed < TimeSpan.FromSeconds(60));
    }

    private static (int Differing, int Directories, long Pending) CompareWithFresh(string root, string dbDir, MonitorOptions options)
    {
        var directory = new IndexDirectory(dbDir, Key);
        Dictionary<ulong, Totals> stored;
        long pending;
        using (IndexStore store = IndexStore.Open(directory.PathOf(directory.Current()!.Value)))
        {
            stored = store.AllTotals();
            pending = store.PendingCount;
        }

        var fresh = new IndexDirectory(dbDir, "fresh");
        fresh.CleanUp();
        long g = fresh.NextGeneration();
        using (var b = new IndexBuilder(fresh.PathOf(g), "layout"))
        {
            new FileLayoutProvider().Enumerate(root, new ExcludingSink(b, new HashSet<ulong>(options.ExcludedDirectories)), CancellationToken.None);
            b.Finish(g, verify: false);
        }

        fresh.Publish(g);
        Dictionary<ulong, Totals> expected;
        using (IndexStore f = IndexStore.Open(fresh.PathOf(g)))
        {
            expected = f.AllTotals();
        }

        int differing = expected.Count(p => !stored.TryGetValue(p.Key, out Totals s) || s != p.Value) + stored.Keys.Count(k => !expected.ContainsKey(k));
        foreach ((ulong d, Totals e) in expected.Where(p => !stored.TryGetValue(p.Key, out Totals s) || s != p.Value).Take(10))
        {
            Console.WriteLine($"    differs {d:X16}: stored {(stored.TryGetValue(d, out Totals s) ? s.ToString() : "missing")}; fresh {e}");
        }

        foreach (ulong d in stored.Keys.Where(k => !expected.ContainsKey(k)).Take(10))
        {
            Console.WriteLine($"    only in the stored index {d:X16}: {stored[d]}");
        }

        return (differing, expected.Count, pending);
    }

    /// <summary>Deleting a journal completes in the background (measured: creating at once fails with error 1178); wait for it.</summary>
    private static void WaitUntilNoJournal(string root)
    {
        using var journal = new UsnJournal(root);
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromMinutes(2))
        {
            try
            {
                journal.Query();
            }
            catch (JournalException e) when (e.Problem == JournalProblem.NotActive)
            {
                return;
            }
            catch (JournalException)
            {
                // Still being deleted.
            }

            Thread.Sleep(500);
        }

        throw new TimeoutException("The journal deletion did not finish within 2 minutes.");
    }

    private static void RunFsutil(params string[] arguments)
    {
        var start = new ProcessStartInfo("fsutil.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in arguments)
        {
            start.ArgumentList.Add(a);
        }

        using Process p = Process.Start(start)!;
        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException($"fsutil {string.Join(' ', arguments)} failed: {p.StandardOutput.ReadToEnd()} {p.StandardError.ReadToEnd()}");
        }
    }

    private sealed class SampleCounter : IUsnRecordVisitor
    {
        public long Records { get; private set; }

        public long Closes { get; private set; }

        public HashSet<ulong> Identities { get; } = [];

        public Dictionary<uint, long> Reasons { get; } = [];

        public void OnRecord(in UsnRecord record)
        {
            Records++;
            Identities.Add(record.FileReference);
            if ((record.Reason & 0x8000_0000) != 0)
            {
                Closes++;
            }

            for (int bit = 0; bit < 32; bit++)
            {
                uint flag = 1u << bit;
                if ((record.Reason & flag) != 0)
                {
                    Reasons[flag] = (Reasons.TryGetValue(flag, out long n) ? n : 0) + 1;
                }
            }
        }
    }
}
