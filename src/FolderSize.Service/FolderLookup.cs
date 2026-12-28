// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace FolderSize.Service;

/// <summary>
/// Finds the folders of one request on a thread of its own, so that a folder that is slow to open
/// cannot hold up the reply (threat model, P11). Any user can make a folder slow: whoever holds
/// it open can make Windows wait for them. When the time is up the reply goes out without the
/// rest, and the open still waiting is cancelled until it ends.
/// </summary>
/// <param name="folders">The paths as sent.</param>
/// <param name="find">Opens and identifies one folder. Runs on the lookup's thread.</param>
/// <param name="ended">Runs when the thread is done, which can be long after the reply.</param>
internal sealed class FolderLookup(string[] folders, Func<string, FolderIdentity?> find, Action ended)
{
    private readonly Lock _lock = new();
    private readonly FolderIdentity?[] _found = new FolderIdentity?[folders.Length];
    private readonly TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SafeWaitHandle? _thread;
    private int _done;
    private bool _abandoned;

    /// <summary>Looks the folders up in order until all are done or the time is up.</summary>
    /// <param name="budget">The time.</param>
    /// <returns>The identities, null for a folder that gets no answer, and how many were reached.</returns>
    public async Task<(FolderIdentity?[] Found, int Reached)> RunAsync(TimeSpan budget)
    {
        var thread = new Thread(Work, maxStackSize: 256 * 1024) { IsBackground = true, Name = "Folder lookup" };
        try
        {
            thread.Start();
        }
        catch
        {
            ended();
            throw;
        }

        try
        {
            await _end.Task.WaitAsync(budget).ConfigureAwait(false);
            _thread?.Dispose();
            return (_found, folders.Length);
        }
        catch (TimeoutException) when (!_end.Task.IsFaulted)
        {
            int reached;
            lock (_lock)
            {
                // From here on the thread changes nothing.
                _abandoned = true;
                reached = _done;
            }

            _ = CancelAsync();
            return (_found, reached);
        }
    }

    private void Work()
    {
        Exception? error = null;
        try
        {
            SafeWaitHandle self = ServiceNative.OpenThread(ServiceNative.ThreadTerminate, inheritHandle: false, ServiceNative.GetCurrentThreadId());
            lock (_lock)
            {
                _thread = self;
            }

            for (int i = 0; i < folders.Length; i++)
            {
                lock (_lock)
                {
                    if (_abandoned)
                    {
                        return;
                    }
                }

                FolderIdentity? folder = find(folders[i]);
                lock (_lock)
                {
                    if (_abandoned)
                    {
                        return; // Possibly cut short by the cancel, so not an answer.
                    }

                    _found[i] = folder;
                    _done = i + 1;
                }
            }
        }
#pragma warning disable CA1031 // Handed to whoever waits for the lookup.
        catch (Exception e)
#pragma warning restore CA1031
        {
            error = e;
        }
        finally
        {
            ended();
            if (error is null)
            {
                _end.SetResult();
            }
            else
            {
                _end.SetException(error);
            }
        }
    }

    // A cancel only reaches an open already waiting, so it is repeated until the thread ends.
    private async Task CancelAsync()
    {
        TimeSpan pause = TimeSpan.FromMilliseconds(20);
        while (!_end.Task.IsCompleted)
        {
            lock (_lock)
            {
                if (_thread is { IsInvalid: false } thread)
                {
                    _ = ServiceNative.CancelSynchronousIo(thread);
                }
            }

            await Task.Delay(pause).ConfigureAwait(false);
            pause = pause < TimeSpan.FromSeconds(5) ? pause * 2 : pause;
        }

        _ = _end.Task.Exception; // The reply is long gone; for example the client left.
        _thread?.Dispose();
    }
}
