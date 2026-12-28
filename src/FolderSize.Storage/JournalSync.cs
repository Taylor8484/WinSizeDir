// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using FolderSize.Indexing;

namespace FolderSize.Storage;

/// <summary>Settings of the journal-driven update loop (SPEC §7; values provisional).</summary>
public sealed class MonitorOptions
{
    /// <summary>How long records are collected after the first one before a batch is applied.</summary>
    public TimeSpan Window { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Pause between non-blocking reads while a window is open.</summary>
    public TimeSpan ReadInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Most identities re-queried in one batch; the rest go to the next batch.</summary>
    public int MaxBatch { get; init; } = 20_000;

    /// <summary>First retry delay for a pending identity; doubled per attempt up to <see cref="RetryMax"/>.</summary>
    public TimeSpan RetryBase { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Longest retry delay.</summary>
    public TimeSpan RetryMax { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Directories whose contents are not indexed: the index's own directory when it is on
    /// the indexed volume (SPEC §4, no self-generated feedback loop).
    /// </summary>
    public IReadOnlySet<ulong> ExcludedDirectories { get; init; } = new HashSet<ulong>();
}

/// <summary>What one batch did.</summary>
/// <param name="Records">Journal records read.</param>
/// <param name="Identities">Distinct identities re-queried, pending retries included.</param>
/// <param name="Failed">Identities whose re-query failed and became pending.</param>
/// <param name="Skipped">Records skipped as excluded or NTFS metadata.</param>
/// <param name="Cursor">The checkpoint stored with the batch.</param>
/// <param name="AppliedUtc">When the transaction committed.</param>
/// <param name="AppliedReferences">The identities whose state was applied.</param>
/// <param name="SizesChanged">Whether any directory now shows another logical size, or is new.</param>
public sealed record BatchInfo(long Records, int Identities, int Failed, long Skipped, long Cursor, DateTime AppliedUtc, IReadOnlyList<ulong> AppliedReferences, bool SizesChanged);

/// <summary>Forwards provider records except those inside excluded directories (the index's own files).</summary>
/// <param name="inner">The sink that receives the rest.</param>
/// <param name="excluded">Directories to leave out, with everything under them; grows as excluded subdirectories are seen.</param>
public sealed class ExcludingSink(IIndexSink inner, ISet<ulong> excluded) : IIndexSink
{
    /// <summary>Records left out.</summary>
    public long Skipped { get; private set; }

    /// <inheritdoc />
    public void OnRoot(FileId128 rootId, ulong volumeSerialNumber) => inner.OnRoot(rootId, volumeSerialNumber);

    /// <inheritdoc />
    public void OnRecord(in FsRecord record)
    {
        if (excluded.Contains(record.FileId.Low) || excluded.Contains(record.ParentId.Low))
        {
            if (record.IsDirectory)
            {
                excluded.Add(record.FileId.Low);
            }

            Skipped++;
            return;
        }

        inner.OnRecord(record);
    }

    /// <inheritdoc />
    public void OnDirectoryFailure(FileId128 directoryId, ReadOnlySpan<char> relativePath, int win32Error, string detail) =>
        inner.OnDirectoryFailure(directoryId, relativePath, win32Error, detail);
}

/// <summary>
/// Keeps one published index current from the volume's change journal (SPEC §7, ADR-005).
/// Each batch: read records from the stored cursor, collect the identities they name,
/// re-read their current state with the file layout re-query, and apply states, pending
/// failures and the new cursor in one transaction. Sizes never come from the journal.
/// </summary>
public sealed class JournalMonitor : IDisposable
{
    private const ulong RecordMask = FileReferences.RecordNumberMask;

    private readonly string _volumeRoot;
    private readonly IndexStore _store;
    private readonly FileLayoutProvider _provider;
    private readonly MonitorOptions _options;
    private readonly UsnJournal _journal;
    private ulong _journalId;

    /// <summary>Opens the journal of <paramref name="volumeRoot"/> for <paramref name="store"/>.</summary>
    /// <param name="volumeRoot">Such as <c>R:\</c>.</param>
    /// <param name="store">The index to keep current; its checkpoint is the cursor.</param>
    /// <param name="provider">The re-query provider.</param>
    /// <param name="options">Loop settings.</param>
    public JournalMonitor(string volumeRoot, IndexStore store, FileLayoutProvider provider, MonitorOptions? options = null)
    {
        _volumeRoot = volumeRoot;
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new MonitorOptions();
        _journal = new UsnJournal(volumeRoot);
    }

    /// <summary>Raised after every committed batch.</summary>
    public event EventHandler<BatchInfo>? BatchApplied;

    /// <summary>
    /// Checks that the stored cursor can continue: same journal identity, cursor not below the
    /// lowest valid USN and not beyond the journal's end. Otherwise the index is stale.
    /// </summary>
    /// <returns>The journal's state.</returns>
    /// <exception cref="JournalException">The index must be rebuilt.</exception>
    public UsnJournalInfo CheckJournal()
    {
        UsnJournalInfo info = _journal.Query();
        ulong? stored = _store.JournalId;
        long cursor = _store.Checkpoint;
        if (stored != info.JournalId)
        {
            throw new JournalException(JournalProblem.Reset, $"The journal identity is {info.JournalId:X16}; the index was built from {stored:X16}.");
        }

        // Records below FirstUsn have been discarded as the journal wrapped; LowestValidUsn can
        // stay lower (measured: it stayed 0 on a wrapped 1 MB journal). The floor is the larger.
        long floor = Math.Max(info.FirstUsn, info.LowestValidUsn);
        if (cursor < floor)
        {
            throw new JournalException(JournalProblem.EntriesDeleted, $"The cursor {cursor} is below the oldest record still in the journal ({floor}): records were lost.");
        }

        if (cursor > info.NextUsn)
        {
            throw new JournalException(JournalProblem.Reset, $"The cursor {cursor} is beyond the journal's end {info.NextUsn}.");
        }

        _journalId = info.JournalId;
        return info;
    }

    /// <summary>
    /// Runs batches until <paramref name="cancellationToken"/> is cancelled. Between batches it
    /// blocks in the journal read, so an idle volume costs no polling.
    /// </summary>
    /// <param name="cancellationToken">Stops the loop, including a blocked read.</param>
    public void Run(CancellationToken cancellationToken)
    {
        CheckJournal();

        // Set before the callback is registered: a cancel that arrives first must still find
        // the loop marked as running, or its cancel attempts stop at once and the blocked read
        // is never interrupted.
        _running = true;
        using CancellationTokenRegistration registration = cancellationToken.Register(() =>
        {
            // Repeat until the loop has ended, however long the current batch takes: one cancel
            // can arrive just before the call starts and be lost, and the read has no timeout
            // of its own (its Timeout field only sets how often NTFS looks for new records).
            ThreadPool.QueueUserWorkItem(_ =>
            {
                while (_running)
                {
                    _journal.CancelPendingRead();
                    Thread.Sleep(50);
                }
            });
        });
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TimeSpan untilRetry = NextRetryIn();
                bool wait = untilRetry > TimeSpan.FromSeconds(5);
                if (ProcessBatch(wait, useWindow: true, checkpointOverride: null, cancellationToken) is null)
                {
                    return; // Cancelled while blocked.
                }

                if (!wait && untilRetry > TimeSpan.Zero)
                {
                    cancellationToken.WaitHandle.WaitOne(untilRetry < _options.Window ? _options.Window : untilRetry);
                }
            }
        }
        finally
        {
            _running = false;
        }
    }

    private volatile bool _running;

    /// <summary>
    /// Applies everything the journal holds up to its end at the time of the call, and every
    /// pending identity that is due, without waiting for new records.
    /// </summary>
    /// <param name="checkpointOverride">Store this cursor instead of the read position (a conservative checkpoint during an initial build).</param>
    /// <param name="cancellationToken">Checked between batches.</param>
    /// <returns>How many distinct identities were re-queried.</returns>
    public long CatchUp(long? checkpointOverride, CancellationToken cancellationToken)
    {
        UsnJournalInfo info = CheckJournal();
        long target = info.NextUsn;
        long identities = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BatchInfo? b = ProcessBatch(wait: false, useWindow: false, checkpointOverride, cancellationToken);
            identities += b?.Identities ?? 0;
            if (b is null || Position >= target || (b.Records == 0 && b.Identities == 0))
            {
                return identities;
            }
        }
    }

    /// <summary>
    /// The journal position the next read starts at. It equals the stored checkpoint, except
    /// during an initial build, where the stored checkpoint is held back conservatively.
    /// </summary>
    public long Position => _position >= 0 ? _position : _store.Checkpoint;

    private long _position = -1;

    private TimeSpan NextRetryIn()
    {
        List<PendingItem> next = _store.DuePending(DateTime.MaxValue, 1);
        return next.Count == 0 ? TimeSpan.MaxValue : next[0].NextAttemptUtc - DateTime.UtcNow;
    }

    /// <summary>One batch. Returns null when a blocking read was cancelled.</summary>
    private BatchInfo? ProcessBatch(bool wait, bool useWindow, long? checkpointOverride, CancellationToken cancellationToken)
    {
        long cursor = Position;
        var collector = new Collector(_options.ExcludedDirectories, _store.Root);
        long records = 0;
        try
        {
            UsnParseResult? first = _journal.Read(_journalId, cursor, wait, collector);
            if (first is null)
            {
                return null;
            }

            records += first.Value.Records;
            cursor = first.Value.NextUsn;
            var window = Stopwatch.StartNew();
            while (collector.Touched.Count < _options.MaxBatch)
            {
                bool windowOpen = useWindow && records > 0 && window.Elapsed < _options.Window;
                if (windowOpen)
                {
                    cancellationToken.WaitHandle.WaitOne(_options.ReadInterval);
                }

                UsnParseResult more = _journal.Read(_journalId, cursor, wait: false, collector)!.Value;
                records += more.Records;
                bool advanced = more.NextUsn != cursor;
                cursor = more.NextUsn;
                if (!advanced && !windowOpen)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        // Due retries join the batch; a journal record for the same identity makes them redundant.
        DateTime now = DateTime.UtcNow;
        Dictionary<ulong, PendingItem> due = _store.DuePending(now, _options.MaxBatch).ToDictionary(p => p.Reference);
        var identities = new HashSet<ulong>(collector.Touched.Keys);
        identities.UnionWith(due.Keys);

        List<CurrentState> states = [];
        List<PendingFailure> failures = [];
        if (identities.Count > 0)
        {
            BatchRequeryResult read = BatchRequery.Read(identities, group => CurrentState.Read(_provider, _volumeRoot, group));
            states = read.States;

            // Nothing is known now about the identities that could not be read. They become
            // pending, the cursor still advances, and their directories show incomplete.
            foreach ((ulong r, string reason) in read.Failed)
            {
                long attempts = due.TryGetValue(r, out PendingItem p) ? p.Attempts : 0;
                ulong parent = collector.Touched.TryGetValue(r, out ulong jp) ? jp : p.Parent;
                failures.Add(new PendingFailure(r, parent, reason, now + Backoff(attempts)));
            }
        }

        long stored = checkpointOverride ?? cursor;
        ApplyResult applied = _store.Apply(states, stored, failures);
        _position = cursor;
        var info = new BatchInfo(records, identities.Count, failures.Count, collector.Skipped, stored, DateTime.UtcNow, states.Select(s => s.Reference).ToList(), applied.SizesChanged);
        BatchApplied?.Invoke(this, info);
        return info;
    }

    private TimeSpan Backoff(long attempts)
    {
        double factor = Math.Pow(2, Math.Min(attempts, 20));
        TimeSpan delay = TimeSpan.FromTicks((long)Math.Min(_options.RetryBase.Ticks * factor, _options.RetryMax.Ticks));
        return delay;
    }

    /// <inheritdoc />
    public void Dispose() => _journal.Dispose();

    /// <summary>Collects the identities records name; keeps the latest parent for each.</summary>
    private sealed class Collector(IReadOnlySet<ulong> excluded, ulong root) : IUsnRecordVisitor
    {
        public Dictionary<ulong, ulong> Touched { get; } = [];

        public long Skipped { get; private set; }

        public void OnRecord(in UsnRecord record)
        {
            ulong file = record.FileReference;
            ulong parent = record.ParentFileReference;
            bool metadata = (file & RecordMask) < 16 && file != root;
            bool metadataParent = (parent & RecordMask) < 16 && parent != root;
            if (metadata || metadataParent || excluded.Contains(parent) || excluded.Contains(file))
            {
                Skipped++;
                return;
            }

            Touched[file] = parent;
        }
    }
}

/// <summary>Counts from an initial build under churn.</summary>
/// <param name="Generation">The published generation.</param>
/// <param name="Attempts">Builds started, the successful one included.</param>
/// <param name="Passes">Reconciliation passes in the successful build.</param>
/// <param name="IdentitiesReconciled">Identities re-queried across those passes.</param>
/// <param name="StartUsn">The journal position captured before enumeration (U0).</param>
/// <param name="Checkpoint">The cursor published: where the last pass started.</param>
public readonly record struct ReconciledBuild(long Generation, int Attempts, int Passes, long IdentitiesReconciled, long StartUsn, long Checkpoint);

/// <summary>
/// The initial build of SPEC §5.4 under live churn: capture the journal position (U0),
/// enumerate into a staging index, replay the journal from U0 in up to three passes,
/// confirm no history was lost, and publish with the cursor at which the last pass started.
/// </summary>
public static class Reconciler
{
    /// <summary>Builds, reconciles and publishes a new generation of <paramref name="volumeRoot"/>.</summary>
    /// <param name="volumeRoot">Such as <c>R:\</c>.</param>
    /// <param name="directory">Where the generations live.</param>
    /// <param name="options">Loop settings; the excluded directories apply to the build too.</param>
    /// <param name="maxPasses">Most reconciliation passes.</param>
    /// <param name="quietThreshold">A pass touching fewer identities than this ends reconciliation.</param>
    /// <param name="maxAttempts">Builds to try before giving up when history is lost during the build.</param>
    /// <param name="cancellationToken">Cancels the build.</param>
    /// <returns>Counts.</returns>
    /// <exception cref="JournalException">No journal, or history lost in every attempt (the journal is too small for the churn).</exception>
    public static ReconciledBuild BuildAndPublish(
        string volumeRoot, IndexDirectory directory, MonitorOptions? options = null, int maxPasses = 3, int quietThreshold = 100,
        int maxAttempts = 3, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(directory);
        options ??= new MonitorOptions();
        var provider = new FileLayoutProvider();
        JournalException? last = null;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            directory.CleanUp();
            long generation = directory.NextGeneration();
            string path = directory.PathOf(generation);
            UsnJournalInfo start;
            using (var journal = new UsnJournal(volumeRoot))
            {
                start = journal.Query();
            }

            using (var builder = new IndexBuilder(path, "layout"))
            {
                provider.Enumerate(volumeRoot, new ExcludingSink(builder, new HashSet<ulong>(options.ExcludedDirectories)), cancellationToken);
                builder.Finish(generation);
            }

            try
            {
                int passes = 0;
                long reconciled = 0;
                long passStart = start.NextUsn;
                using (IndexStore store = IndexStore.Open(path))
                {
                    store.SetJournal(start.JournalId, start.NextUsn);
                    using var monitor = new JournalMonitor(volumeRoot, store, provider, options);
                    for (passes = 1; passes <= maxPasses; passes++)
                    {
                        long touched = monitor.CatchUp(passStart, cancellationToken);
                        reconciled += touched;
                        if (touched < quietThreshold || passes == maxPasses)
                        {
                            break;
                        }

                        passStart = monitor.Position; // The next pass starts where this one ended.
                    }

                    // Confirm the journal is the same one and still holds everything from the
                    // conservative checkpoint; otherwise the build may have missed history.
                    monitor.CheckJournal();
                    store.SetJournal(start.JournalId, passStart);
                    if (!store.Verify().IsConsistent)
                    {
                        throw new InvalidDataException("The reconciled index failed verification.");
                    }
                }

                directory.Publish(generation);
                return new ReconciledBuild(generation, attempt, passes, reconciled, start.NextUsn, passStart);
            }
            catch (JournalException e) when (e.Problem is JournalProblem.EntriesDeleted or JournalProblem.Reset)
            {
                last = e;
            }
        }

        throw new JournalException(JournalProblem.EntriesDeleted,
            $"History was lost during {maxAttempts} builds in a row: the change journal is too small for this volume's activity. {last?.Message}");
    }
}
