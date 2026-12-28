// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace FolderSize.Service;

/// <summary>
/// Which drives have changed, told to those who wait at a limited rate (ADR-012, threat model
/// P14). The rate is one limit per drive for everybody, so a client gains nothing by connecting
/// again. Nothing runs while nobody waits.
/// </summary>
/// <param name="interval">The shortest time between two signals for a drive.</param>
/// <param name="clock">The time since some moment; for tests.</param>
public sealed class DriveChanges(TimeSpan interval, Func<TimeSpan>? clock = null)
{
    /// <summary>The number of drive letters.</summary>
    internal const int Letters = 26;

    private readonly Func<TimeSpan> _clock = clock ?? (() => TimeSpan.FromMilliseconds(Environment.TickCount64));
    private readonly Lock _lock = new();
    private readonly Drive[] _drives = new Drive[Letters];
    private TaskCompletionSource _signal = NewSignal();

    /// <summary>The shortest time between two signals for a drive unless a test says otherwise.</summary>
    public static TimeSpan DefaultInterval { get; } = TimeSpan.FromSeconds(10);

    /// <summary>Records a change. The new sizes must already be there for those who ask.</summary>
    /// <param name="letter">The drive, A to Z.</param>
    public void Report(char letter)
    {
        TaskCompletionSource? signal = null;
        lock (_lock)
        {
            ref Drive drive = ref _drives[letter - 'A'];
            bool first = !drive.Waiting;
            drive.Waiting = true;
            _ = Publish(letter - 'A', _clock());
            if (first)
            {
                // Signalled, or too soon: then those who wait have to learn when it is due.
                signal = _signal;
                _signal = NewSignal();
            }
        }

        signal?.SetResult();
    }

    /// <summary>What has been signalled since <paramref name="seen"/>, which is brought up to date.</summary>
    /// <param name="drives">The drives of interest, A to Z.</param>
    /// <param name="seen">What the caller was told before, from <see cref="NothingSeen"/>.</param>
    /// <param name="signal">Ends when it is worth asking again, whatever the drive.</param>
    /// <param name="due">How long until a change already recorded may be signalled, or null.</param>
    /// <returns>The changed drives.</returns>
    internal IReadOnlyList<char> Since(IReadOnlyList<char> drives, long[] seen, out Task signal, out TimeSpan? due)
    {
        var changed = new List<char>();
        due = null;
        lock (_lock)
        {
            TimeSpan now = _clock();
            foreach (char letter in drives)
            {
                int i = letter - 'A';

                // Others who wait for this drive were given the same `due`.
                _ = Publish(i, now);
                if (_drives[i].Waiting)
                {
                    TimeSpan left = _drives[i].Last + interval - now;
                    due = due is null || left < due ? left : due;
                }

                if (seen[i] != _drives[i].Signals)
                {
                    seen[i] = _drives[i].Signals;
                    changed.Add(letter);
                }
            }

            signal = _signal.Task;
        }

        return changed;
    }

    /// <summary>For a client that was told nothing yet: every drive counts as changed.</summary>
    /// <returns>A value for <see cref="Since"/>.</returns>
    internal static long[] NothingSeen()
    {
        long[] seen = new long[Letters];
        Array.Fill(seen, -1);
        return seen;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Makes a recorded change visible, if the last one was long enough ago.
    private bool Publish(int drive, TimeSpan now)
    {
        ref Drive d = ref _drives[drive];
        if (!d.Waiting || (d.Signals > 0 && now - d.Last < interval))
        {
            return false;
        }

        d.Waiting = false;
        d.Last = now;
        d.Signals++;
        return true;
    }

    private struct Drive
    {
        public long Signals;
        public TimeSpan Last;
        public bool Waiting; // Changed, but not signalled yet.
    }
}
