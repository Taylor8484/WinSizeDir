// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using FolderSize.Indexing;
using FolderSize.Ipc;
using FolderSize.Storage;
using Microsoft.Win32.SafeHandles;

namespace FolderSize.Service;

/// <summary>What a volume's index can currently answer.</summary>
public enum VolumeState
{
    /// <summary>Not indexed, or it cannot be at the moment.</summary>
    Unavailable = 0,

    /// <summary>Being built, or catching up with changes made while the service was not running.</summary>
    Building = 1,

    /// <summary>Kept current.</summary>
    Ready = 2,
}

/// <summary>
/// Owns the index of one volume: opens or builds it, keeps it current from the change journal,
/// rebuilds it when history was lost, and answers from it. Totals are only given while the index
/// is being kept current; an index that may be stale answers nothing (SPEC §7).
/// </summary>
/// <param name="root">The volume root, such as <c>T:\</c>.</param>
/// <param name="directory">The protected folder for the index.</param>
/// <param name="service">The service's own SID when it runs restricted, or null.</param>
public sealed class VolumeIndexer(string root, string directory, SecurityIdentifier? service)
{
    /// <summary>
    /// Until the disclosure policy is accepted (ADR-008) only test volumes are indexed, the ones
    /// with the label the test scripts give them.
    /// </summary>
    internal const string TestVolumeLabel = "FSFIXTURE";

    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LastRetry = TimeSpan.FromMinutes(5);

    private readonly Lock _lock = new();
    private Guid _volume;
    private IndexQuery? _index;
    private VolumeState _state;
    private VolumeProblem _problem;
    private bool _asked; // An administrator wants the index gone, and it is not gone yet.
    private bool _fresh; // An index is being built from nothing, so asking again changes nothing.
    private Action? _interrupt;

    /// <summary>Measures the drive that holds the index; replaced in tests.</summary>
    internal Func<DiskSpace> Space { get; init; } = () => DiskSpace.Of(directory);

    /// <summary>How often the space is measured.</summary>
    internal TimeSpan SpaceInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Raised when the state changes, with the error that caused it if there was one. Do not log an error's message: it could hold a name.</summary>
    public event Action<VolumeState, Exception?>? Changed;

    /// <summary>Raised after a folder's size has changed, and after the volume starts or stops giving sizes.</summary>
    public event Action? SizesChanged;

    /// <summary>Raised when a rebuild has been asked for and accepted.</summary>
    public event Action? RebuildAsked;

    /// <summary>The current state.</summary>
    public VolumeState State
    {
        get
        {
            lock (_lock)
            {
                return _state;
            }
        }
    }

    /// <summary>The volume's state, with what is wrong if it is unavailable.</summary>
    public VolumeReport Report
    {
        get
        {
            lock (_lock)
            {
                return new VolumeReport(root[0], _state switch
                {
                    VolumeState.Ready => VolumeStatus.Ready,
                    VolumeState.Building => VolumeStatus.Building,
                    _ => VolumeStatus.Unavailable,
                }, _problem);
            }
        }
    }

    /// <summary>The total of a folder, if it is on this volume.</summary>
    /// <param name="folder">The folder.</param>
    /// <returns>The answer.</returns>
    public FolderAnswer Find(FolderIdentity folder)
    {
        // Held while reading, so the index cannot be closed in the middle.
        lock (_lock)
        {
            if (_state == VolumeState.Unavailable || folder.Volume != _volume || folder.Id.High != 0)
            {
                return new FolderAnswer(FolderStatus.NotAvailable, 0);
            }

            if (_index is null)
            {
                return new FolderAnswer(FolderStatus.Pending, 0);
            }

            return _index.GetTotals(folder.Id.Low) switch
            {
                null => new FolderAnswer(FolderStatus.NotAvailable, 0),
                { LogicalComplete: true } t => new FolderAnswer(FolderStatus.Ready, (long)t.Logical),
                _ => new FolderAnswer(FolderStatus.Unknown, 0),
            };
        }
    }

    /// <summary>
    /// Throws the index away and builds it again. Returns at once; no sizes are given from then
    /// on until the new index is ready. Does nothing while an index is already being built.
    /// </summary>
    public void Rebuild()
    {
        bool hide;
        lock (_lock)
        {
            if (_fresh)
            {
                return;
            }

            _asked = true;
            _interrupt?.Invoke(); // Ends the current work, or the wait before the next attempt.
            hide = _state == VolumeState.Ready;
            if (hide)
            {
                // Here and not later: by then the new index could be ready.
                _state = VolumeState.Building;
                _index?.Dispose();
                _index = null;
            }
        }

        RebuildAsked?.Invoke();
        if (hide)
        {
            Changed?.Invoke(VolumeState.Building, null);
            SizesChanged?.Invoke();
        }
    }

    /// <summary>Works until cancelled. Errors are reported through <see cref="Changed"/> and retried, more slowly each time.</summary>
    /// <param name="cancellationToken">Stops the work.</param>
    public void Run(CancellationToken cancellationToken)
    {
        bool rebuild = false;
        TimeSpan retry = FirstRetry;
        while (!cancellationToken.IsCancellationRequested)
        {
            using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_lock)
            {
                _interrupt = run.Cancel;
            }

            try
            {
                Attempt(ref rebuild, ref retry, run.Token);
            }
            finally
            {
                lock (_lock)
                {
                    _interrupt = null;
                }
            }
        }

        Set(VolumeState.Unavailable, null, null);
    }

    // One attempt and the wait after it. Cancelled to stop, or to start again with a rebuild.
    private void Attempt(ref bool rebuild, ref TimeSpan retry, CancellationToken cancellationToken)
    {
        Exception? error = null;
        try
        {
            RunOnce(ref rebuild, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
#pragma warning disable CA1031 // One volume's trouble must not stop the service; it is reported and retried.
        catch (Exception e)
#pragma warning restore CA1031
        {
            error = e;
            rebuild |= NeedsRebuild(e);
        }

        lock (_lock)
        {
            _fresh = false;
        }

        // A volume that worked and then failed starts again from the short delay.
        retry = State == VolumeState.Ready ? FirstRetry : retry;
        if (!cancellationToken.IsCancellationRequested)
        {
            Set(VolumeState.Unavailable, null, error);
            cancellationToken.WaitHandle.WaitOne(retry);
            retry = retry * 2 < LastRetry ? retry * 2 : LastRetry;
            while (error is LowDiskSpaceException && !HasRoom() && !cancellationToken.IsCancellationRequested)
            {
                cancellationToken.WaitHandle.WaitOne(SpaceInterval);
            }
        }

        if (cancellationToken.IsCancellationRequested)
        {
            retry = FirstRetry;
        }
    }

    private bool HasRoom()
    {
        try
        {
            return Space().HasRoom;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true; // Trying again reports what is wrong.
        }
    }

    /// <summary>Whether the stored index can no longer be continued.</summary>
    internal static bool NeedsRebuild(Exception error) =>
        error is JournalException { Problem: JournalProblem.EntriesDeleted or JournalProblem.Reset } || IndexQuery.NeedsRebuild(error);

    private void RunOnce(ref bool rebuild, CancellationToken cancellationToken)
    {
        if (new DriveInfo(root) is not { DriveType: DriveType.Fixed, DriveFormat: "NTFS", VolumeLabel: TestVolumeLabel })
        {
            throw new NotSupportedException("Only test volumes are indexed until ADR-008 is accepted.");
        }

        Guid volume = Identify(root).Volume;
        IndexDirectory indexes = IndexDirectory.OpenProtected(directory, "vol-" + volume.ToString("N"), service);
        FolderIdentity own = Identify(directory);
        var options = new MonitorOptions
        {
            ExcludedDirectories = own.Volume == volume ? new HashSet<ulong> { own.Id.Low } : [],
        };

        bool asked;
        lock (_lock)
        {
            _volume = volume;
            asked = _asked;
            _fresh = asked;
        }

        if (asked)
        {
            // Before anything else that can fail, so that the old index never comes back, not
            // even after a restart, and its space is free again.
            indexes.Discard();
            rebuild = true;
            lock (_lock)
            {
                _asked = false;
            }
        }

        using var pause = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bool low = false;
        void CheckSpace()
        {
            try
            {
                if (Space().IsLow)
                {
                    Volatile.Write(ref low, true);
                    pause.Cancel();
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                // The drive is gone, which the index itself will report, or this run has ended.
            }
        }

        CheckSpace();
        using var timer = new Timer(_ => CheckSpace(), null, SpaceInterval, SpaceInterval);
        try
        {
            pause.Token.ThrowIfCancellationRequested();
            Index(indexes, options, ref rebuild, CheckSpace, pause.Token);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref low) && !cancellationToken.IsCancellationRequested)
        {
        }

        if (Volatile.Read(ref low) && !cancellationToken.IsCancellationRequested)
        {
            throw new LowDiskSpaceException();
        }
    }

    private void Index(IndexDirectory indexes, MonitorOptions options, ref bool rebuild, Action checkSpace, CancellationToken cancellationToken)
    {
        Set(VolumeState.Building, null, null);
        if (rebuild || indexes.Current() is null)
        {
            lock (_lock)
            {
                cancellationToken.ThrowIfCancellationRequested(); // Asked just before this: start over.
                _fresh = true;
            }

            try
            {
                Reconciler.BuildAndPublish(root, indexes, options, cancellationToken: cancellationToken);
            }
            catch
            {
                indexes.CleanUp(); // Half an index must not go on filling the disk (V4).
                throw;
            }

            rebuild = false;
        }

        string path = indexes.PathOf(indexes.Current() ?? throw new InvalidDataException("The index just published is missing."));
        using IndexStore store = IndexStore.Open(path);
        using var monitor = new JournalMonitor(root, store, new FileLayoutProvider(), options);
        monitor.BatchApplied += (_, batch) =>
        {
            checkSpace(); // Many large batches can fit between two ticks of the timer.
            if (batch.SizesChanged && State == VolumeState.Ready)
            {
                SizesChanged?.Invoke();
            }
        };
        monitor.CatchUp(checkpointOverride: null, cancellationToken);
        IndexQuery query = IndexQuery.Open(path);
        lock (_lock)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                query.Dispose(); // Perhaps for a rebuild: then these sizes are not wanted.
                return;
            }

            _fresh = false;
            _state = VolumeState.Ready;
            _index = query;
        }

        Changed?.Invoke(VolumeState.Ready, null);
        SizesChanged?.Invoke();
        monitor.Run(cancellationToken);
    }

    /// <summary>What to tell an administrator about an error.</summary>
    internal static VolumeProblem ProblemOf(Exception? error) => error switch
    {
        null => VolumeProblem.None,
        JournalException { Problem: JournalProblem.NotActive or JournalProblem.DeleteInProgress } => VolumeProblem.NoJournal,
        NotSupportedException => VolumeProblem.NotATestVolume,
        LowDiskSpaceException => VolumeProblem.LowSpace,
        _ => VolumeProblem.Other,
    };

    private static FolderIdentity Identify(string folder)
    {
        using SafeFileHandle? handle = Folders.Accept(folder) is string path ? Folders.Open(path) : null;
        return (handle is null ? null : Folders.Identify(handle)) ?? throw new IOException("A folder the service needs cannot be opened.");
    }

    private void Set(VolumeState state, IndexQuery? index, Exception? error)
    {
        bool changed;
        bool gaveSizes;
        lock (_lock)
        {
            changed = _state != state;
            gaveSizes = _state == VolumeState.Ready;
            _state = state;
            _problem = ProblemOf(error);
            _index?.Dispose();
            _index = index;
        }

        if (changed || error is not null)
        {
            Changed?.Invoke(state, error);
        }

        if (changed && gaveSizes)
        {
            SizesChanged?.Invoke();
        }
    }
}

/// <summary>Several volumes as one source of totals.</summary>
public sealed class IndexedVolumes : IFolderTotals
{
    private readonly IReadOnlyList<VolumeIndexer> _volumes;

    /// <summary>Follows the volumes from now on; none may be running yet.</summary>
    /// <param name="volumes">The volumes' indexers.</param>
    public IndexedVolumes(IReadOnlyList<VolumeIndexer> volumes)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        _volumes = volumes;
        foreach (VolumeIndexer volume in volumes)
        {
            char letter = volume.Report.Letter;
            volume.SizesChanged += () => Changes.Report(letter);
        }
    }

    /// <inheritdoc />
    public DriveChanges Changes { get; } = new(DriveChanges.DefaultInterval);

    /// <inheritdoc />
    public IReadOnlyList<VolumeReport> Report() => [.. _volumes.Select(v => v.Report)];

    /// <inheritdoc />
    public bool Rebuild(char letter)
    {
        VolumeIndexer? volume = _volumes.FirstOrDefault(v => v.Report.Letter == letter);
        volume?.Rebuild();
        return volume is not null;
    }

    /// <inheritdoc />
    public FolderAnswer Find(FolderIdentity folder)
    {
        foreach (VolumeIndexer volume in _volumes)
        {
            FolderAnswer answer = volume.Find(folder);
            if (answer.Status != FolderStatus.NotAvailable)
            {
                return answer;
            }
        }

        return new FolderAnswer(FolderStatus.NotAvailable, 0);
    }
}
