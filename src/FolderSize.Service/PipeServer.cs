// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using FolderSize.Ipc;
using Microsoft.Win32.SafeHandles;

namespace FolderSize.Service;

/// <summary>Limits and identity of the pipe server. The defaults are provisional (ADR-007).</summary>
public sealed class PipeServerOptions
{
    /// <summary>The pipe's name, without <c>\\.\pipe\</c>.</summary>
    public string PipeName { get; init; } = Protocol.PipeName;

    /// <summary>The service's own SID, needed when it runs with a restricted service SID; otherwise null.</summary>
    public SecurityIdentifier? Service { get; init; }

    /// <summary>Most connections at once, below the 255 Windows allows.</summary>
    public int MaxConnections { get; init; } = 64;

    /// <summary>Most connections at once from one user, and from one Windows session.</summary>
    public int MaxConnectionsPerUser { get; init; } = 8;

    /// <summary>How long a new connection may take to send its first request, and how long a reply may wait to be read.</summary>
    public TimeSpan MessageTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a later request may take to arrive, counted from the reply before it.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>After this long a request is answered, with Busy for the folders not yet opened.</summary>
    public TimeSpan RequestBudget { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Most requests of one user with folders still being opened, those already answered included.</summary>
    public int MaxLookupsPerUser { get; init; } = 8;

    /// <summary>Opens a folder as the caller; replaced in tests.</summary>
    internal Func<string, SafeFileHandle?> OpenFolder { get; init; } = Folders.Open;
}

/// <summary>
/// Answers folder size requests on a local named pipe (ADR-007). Every request is checked on its
/// own against the user Windows says is asking; no permission is remembered (ADR-008). The
/// identifiers P1 to P16 below are those of docs/security/threat-model.md.
/// </summary>
public sealed class PipeServer : IAsyncDisposable
{
    private readonly PipeServerOptions _options;
    private readonly IFolderTotals _totals;
    private readonly Func<bool> _showToEveryone;
    private readonly Quota _connections = new();
    private readonly ConcurrentDictionary<Task, byte> _active = new();
    private NamedPipeServerStream? _listener;

    /// <summary>Takes the pipe's name; <see cref="RunAsync"/> starts answering.</summary>
    /// <param name="totals">Where totals come from.</param>
    /// <param name="showToEveryone">The administrator's setting, read for every request.</param>
    /// <param name="options">Limits and identity, or null for the defaults.</param>
    /// <exception cref="UnauthorizedAccessException">Another process already has the pipe's name (P6).</exception>
    /// <exception cref="Win32Exception">The pipe cannot be created, for example without elevation.</exception>
    public PipeServer(IFolderTotals totals, Func<bool> showToEveryone, PipeServerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(totals);
        ArgumentNullException.ThrowIfNull(showToEveryone);
        _totals = totals;
        _showToEveryone = showToEveryone;
        _options = options ?? new PipeServerOptions();
        ArgumentOutOfRangeException.ThrowIfGreaterThan(_options.MaxConnections, (int)ServiceNative.PipeUnlimitedInstances - 2, nameof(options));
        _listener = Create(first: true);
    }

    /// <summary>Raised when a connection ends in an unexpected error. Handlers must not log messages that could hold a path.</summary>
    public event EventHandler<Exception>? ConnectionFailed;

    /// <summary>Answers requests until cancelled, then ends every connection.</summary>
    /// <param name="cancellationToken">Stops the server.</param>
    /// <returns>A task that ends when all connections have.</returns>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                NamedPipeServerStream current = _listener ?? throw new ObjectDisposedException(nameof(PipeServer));
                bool connected = true;
                try
                {
                    await current.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    connected = false; // The client left before it was accepted.
                }

                // The next instance exists before this one can end, so the name is never free
                // for another process to take.
                _listener = await CreateNextAsync(cancellationToken).ConfigureAwait(false);
                if (connected)
                {
                    Track(Task.Run(() => ServeAsync(current, cancellationToken), CancellationToken.None));
                }
                else
                {
                    await current.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            await Task.WhenAll(_active.Keys).ConfigureAwait(false);
        }
    }

    /// <summary>Gives up the pipe's name. Cancel <see cref="RunAsync"/> and wait for it first.</summary>
    /// <returns>A task.</returns>
    public async ValueTask DisposeAsync()
    {
        if (_listener is not null)
        {
            await _listener.DisposeAsync().ConfigureAwait(false);
            _listener = null;
        }
    }

    private void Track(Task task)
    {
        _active[task] = 0;
        _ = task.ContinueWith(t => _active.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task<NamedPipeServerStream> CreateNextAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                return Create(first: false);
            }
            catch (Win32Exception e)
            {
                // Short of memory. The caller still holds its instance, and with it the name.
                ConnectionFailed?.Invoke(this, e);
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private unsafe NamedPipeServerStream Create(bool first)
    {
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var security = new PipeSecurity();
        security.SetOwner(administrators); // What clients check (P6).
        void Rule(SecurityIdentifier sid, PipeAccessRights rights, AccessControlType type) => security.AddAccessRule(new PipeAccessRule(sid, rights, type));
        Rule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny); // P8
        Rule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow);
        Rule(administrators, PipeAccessRights.FullControl, AccessControlType.Allow);
        Rule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow); // P9: no new instances.
        if (_options.Service is not null)
        {
            Rule(_options.Service, PipeAccessRights.FullControl, AccessControlType.Allow);
        }

        SafePipeHandle handle;
        fixed (byte* descriptor = security.GetSecurityDescriptorBinaryForm())
        {
            var attributes = new ServiceNative.SecurityAttributes
            {
                Length = (uint)sizeof(ServiceNative.SecurityAttributes),
                SecurityDescriptor = (IntPtr)descriptor,
            };
            handle = ServiceNative.CreateNamedPipe(
                @"\\.\pipe\" + _options.PipeName,
                ServiceNative.PipeAccessDuplex | ServiceNative.FileFlagOverlapped | (first ? ServiceNative.FileFlagFirstPipeInstance : 0),
                ServiceNative.PipeRejectRemoteClients, // P8
                ServiceNative.PipeUnlimitedInstances, 4096, 4096, 0, in attributes);
        }

        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw first && error == ServiceNative.ErrorAccessDenied
                ? new UnauthorizedAccessException("Another process already uses the service's pipe name.")
                : new Win32Exception(error);
        }

        return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        var held = new List<string>();
        try
        {
            await using (pipe.ConfigureAwait(false))
            {
                // The user is only known once a request has been read, so until then the limit is
                // per Windows session (P11).
                if (_active.Count > _options.MaxConnections
                    || !ServiceNative.GetNamedPipeClientSessionId(pipe.SafePipeHandle, out uint session)
                    || !Hold(string.Create(CultureInfo.InvariantCulture, $"session {session}"), held))
                {
                    return;
                }

                await ConverseAsync(pipe, held, stop).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or OperationCanceledException)
        {
            // The client left, broke the protocol, took too long, or the server is stopping.
        }
#pragma warning disable CA1031 // One connection must not stop the service; the error is reported.
        catch (Exception e)
#pragma warning restore CA1031
        {
            ConnectionFailed?.Invoke(this, e);
        }
        finally
        {
            foreach (string key in held)
            {
                _connections.Release(key);
            }
        }
    }

    private bool Hold(string key, List<string> held)
    {
        if (!_connections.TryTake(key, _options.MaxConnectionsPerUser))
        {
            return false;
        }

        held.Add(key);
        return true;
    }

    private async Task ConverseAsync(NamedPipeServerStream pipe, List<string> held, CancellationToken stop)
    {
        string? user = null;
        while (true)
        {
            using var time = CancellationTokenSource.CreateLinkedTokenSource(stop);
            time.CancelAfter(user is null ? _options.MessageTimeout : _options.IdleTimeout);
            byte[]? message = await Protocol.ReadMessageAsync(pipe, time.Token).ConfigureAwait(false);
            if (message is null)
            {
                return;
            }

            ReplyStatus status = Protocol.DecodeRequest(message, out uint id, out Operation operation, out string[] folders);
            FolderAnswer[] answers = [];
            byte[]? report = null;
            if (status == ReplyStatus.Ok)
            {
                Caller caller = AsClient(pipe, Caller.OfCurrentThread);
                if (user is null && !Hold(caller.UserSid, held))
                {
                    status = ReplyStatus.Busy;
                }
                else
                {
                    user ??= caller.UserSid;
                    if (caller.UserSid != user)
                    {
                        return; // One connection belongs to one user.
                    }

                    bool sizes = caller.MaySeeTotals(_showToEveryone());
                    if (operation == Operation.GetStatus && caller.MaySeeStatus)
                    {
                        // P13: what is wrong with a volume is for administrators.
                        report = Protocol.EncodeStatusReply(id, sizes, [.. _totals.Report().Select(v => caller.IsAdministrator ? v : v with { Problem = VolumeProblem.None })]);
                    }
                    else if (operation == Operation.Rebuild && caller.MayAdminister)
                    {
                        report = Protocol.EncodeRebuildReply(id, _totals.Rebuild(folders[0][0]));
                    }
                    else if (operation == Operation.GetFolderSizes && sizes)
                    {
                        answers = await AnswerAsync(pipe, user, folders).ConfigureAwait(false);
                    }
                    else
                    {
                        status = ReplyStatus.NotPermitted;
                    }
                }
            }

            time.CancelAfter(_options.MessageTimeout);
            await pipe.WriteAsync(report ?? Protocol.EncodeReply(id, status, answers), time.Token).ConfigureAwait(false);
            if (status is ReplyStatus.WrongVersion or ReplyStatus.BadRequest or ReplyStatus.Busy)
            {
                // Closing the pipe would discard a reply not yet read, so let the client close first.
                time.CancelAfter(TimeSpan.FromSeconds(1));
                _ = await pipe.ReadAsync(new byte[1], time.Token).ConfigureAwait(false);
                return;
            }
        }
    }

    private async Task<FolderAnswer[]> AnswerAsync(NamedPipeServerStream pipe, string user, string[] folders)
    {
        var answers = new FolderAnswer[folders.Length];
        Array.Fill(answers, new FolderAnswer(FolderStatus.Busy, 0));

        // Lookups that outlive their request still count, for this user and in all.
        string key = "lookups " + user;
        if (!_connections.TryTake(key, _options.MaxLookupsPerUser))
        {
            return answers;
        }

        if (!_connections.TryTake("lookups", _options.MaxConnections))
        {
            _connections.Release(key);
            return answers;
        }

        var lookup = new FolderLookup(folders, folder => Identify(pipe, folder), () =>
        {
            _connections.Release("lookups");
            _connections.Release(key);
        });
        (FolderIdentity?[] found, int reached) = await lookup.RunAsync(_options.RequestBudget).ConfigureAwait(false);
        for (int i = 0; i < reached; i++)
        {
            // P3: every reason for having no answer looks the same.
            answers[i] = found[i] is FolderIdentity folder ? _totals.Find(folder) : new FolderAnswer(FolderStatus.NotAvailable, 0);
        }

        return answers;
    }

    private FolderIdentity? Identify(NamedPipeServerStream pipe, string folder)
    {
        if (Folders.Accept(folder) is not string path)
        {
            return null;
        }

        using SafeFileHandle? handle = AsClient(pipe, () => _options.OpenFolder(path)); // P1
        return handle is null ? null : Folders.Identify(handle);
    }

    /// <summary>Runs <paramref name="body"/> on this thread as the user who sent the last message.</summary>
    private static T AsClient<T>(NamedPipeServerStream pipe, Func<T> body)
    {
        // On failure the thread is still the service, so nothing may run (P1).
        if (!ServiceNative.ImpersonateNamedPipeClient(pipe.SafePipeHandle))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        try
        {
            return body();
        }
        finally
        {
            if (!ServiceNative.RevertToSelf())
            {
                // This thread would go on as someone else, in a pool shared by all requests.
                Environment.FailFast("Could not stop impersonating a client.");
            }
        }
    }

    /// <summary>Counts what each key holds.</summary>
    internal sealed class Quota
    {
        private readonly Dictionary<string, int> _held = new(StringComparer.Ordinal);

        public bool TryTake(string key, int limit)
        {
            lock (_held)
            {
                int held = _held.GetValueOrDefault(key);
                if (held >= limit)
                {
                    return false;
                }

                _held[key] = held + 1;
                return true;
            }
        }

        public void Release(string key)
        {
            lock (_held)
            {
                if (--_held[key] == 0)
                {
                    _held.Remove(key);
                }
            }
        }
    }
}
