// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace FolderSize.Ipc;

/// <summary>
/// A connection to the service. The service has to open folders as this user, so the connection
/// lets the other end act as this user. That is safe only with the real service, so the owner of
/// the pipe is checked before anything is sent (threat model, P6 and P7).
/// </summary>
/// <remarks>One request at a time; not thread-safe.</remarks>
public sealed partial class FolderSizeClient : IAsyncDisposable
{
    // Individual rights: GENERIC_WRITE would also ask for the right to create pipe instances,
    // which only the service has.
    private const uint Access = 0x0001 /* FILE_READ_DATA */ | 0x0002 /* FILE_WRITE_DATA */ | 0x0080 /* FILE_READ_ATTRIBUTES */
        | 0x0100 /* FILE_WRITE_ATTRIBUTES */ | 0x0002_0000 /* READ_CONTROL */ | 0x0010_0000 /* SYNCHRONIZE */;

    private const uint Flags = 0x4000_0000 /* FILE_FLAG_OVERLAPPED */ | 0x0010_0000 /* SECURITY_SQOS_PRESENT */ | 0x0002_0000 /* SECURITY_IMPERSONATION */;
    private const uint OpenExisting = 3;
    private const int ErrorPipeBusy = 231;

    private readonly NamedPipeClientStream _pipe;
    private uint _lastId;

    private FolderSizeClient(NamedPipeClientStream pipe) => _pipe = pipe;

    /// <summary>Connects to the service.</summary>
    /// <param name="timeout">How long to wait while all of the service's connections are in use.</param>
    /// <param name="pipeName">The pipe's name; for tests.</param>
    /// <returns>The connection.</returns>
    /// <exception cref="Win32Exception">The service is not running or refused the connection.</exception>
    /// <exception cref="SecurityException">The pipe does not belong to the service. Nothing was sent.</exception>
    public static FolderSizeClient Connect(TimeSpan timeout, string pipeName = Protocol.PipeName)
    {
        string path = @"\\.\pipe\" + pipeName;
        var clock = Stopwatch.StartNew();
        while (true)
        {
            SafePipeHandle handle = CreateFile(path, Access, 0, 0, OpenExisting, Flags, 0);
            if (!handle.IsInvalid)
            {
                return Verified(handle);
            }

            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            TimeSpan left = timeout - clock.Elapsed;
            if (error != ErrorPipeBusy || left <= TimeSpan.Zero)
            {
                throw new Win32Exception(error);
            }

            // Fails when the time is up or the pipe is gone; the next attempt reports which.
            _ = WaitNamedPipe(path, (uint)Math.Clamp(left.TotalMilliseconds, 1, 60_000));
        }
    }

    /// <summary>Asks for the totals of up to <see cref="Protocol.MaxFolders"/> folders.</summary>
    /// <param name="folders">Full local paths, such as <c>C:\Users</c>.</param>
    /// <param name="cancellationToken">Ends the wait; the connection cannot be used afterwards.</param>
    /// <returns>The reply. When its status is Ok it has one answer per folder, in order.</returns>
    /// <exception cref="IOException">The connection was closed.</exception>
    /// <exception cref="InvalidDataException">The reply is malformed.</exception>
    public async Task<Reply> GetFolderSizesAsync(IReadOnlyList<string> folders, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(folders);
        uint id = unchecked(++_lastId);
        Reply reply = Protocol.DecodeReply(await AskAsync(Protocol.EncodeRequest(id, folders), cancellationToken).ConfigureAwait(false));
        if (reply.Id != id || (reply.Status == ReplyStatus.Ok && reply.Folders.Count != folders.Count))
        {
            throw new InvalidDataException("The reply does not match the request.");
        }

        return reply;
    }

    /// <summary>Asks for the service's status, as far as this user may know it.</summary>
    /// <param name="cancellationToken">Ends the wait; the connection cannot be used afterwards.</param>
    /// <returns>The report.</returns>
    /// <exception cref="IOException">The connection was closed.</exception>
    /// <exception cref="InvalidDataException">The reply is malformed.</exception>
    public async Task<ServiceReport> GetStatusAsync(CancellationToken cancellationToken)
    {
        uint id = unchecked(++_lastId);
        ServiceReport report = Protocol.DecodeStatusReply(await AskAsync(Protocol.EncodeStatusRequest(id), cancellationToken).ConfigureAwait(false), out uint answered);
        return answered == id ? report : throw new InvalidDataException("The reply does not match the request.");
    }

    /// <summary>Asks the service to throw a volume's index away and build it again. Takes a program started as administrator.</summary>
    /// <param name="letter">The drive letter, A to Z.</param>
    /// <param name="cancellationToken">Ends the wait; the connection cannot be used afterwards.</param>
    /// <returns>Ok when the rebuild has been accepted; <see cref="GetStatusAsync"/> tells how it goes.</returns>
    /// <exception cref="IOException">The connection was closed.</exception>
    /// <exception cref="InvalidDataException">The reply is malformed.</exception>
    public async Task<ReplyStatus> RebuildAsync(char letter, CancellationToken cancellationToken)
    {
        uint id = unchecked(++_lastId);
        ReplyStatus status = Protocol.DecodeRebuildReply(await AskAsync(Protocol.EncodeRebuildRequest(id, letter), cancellationToken).ConfigureAwait(false), out uint answered);
        return answered == id ? status : throw new InvalidDataException("The reply does not match the request.");
    }

    /// <summary>
    /// Waits until a size on one of the drives has changed, or a drive starts or stops giving
    /// sizes. The first wait on a connection returns every indexed drive at once: ask for all sizes then.
    /// After a while without a change it returns none; wait again. Nothing is missed in between.
    /// </summary>
    /// <remarks>Takes a connection of its own, since each one answers one request at a time.</remarks>
    /// <param name="drives">Drive letters, A to Z.</param>
    /// <param name="cancellationToken">Ends the wait; the connection cannot be used afterwards.</param>
    /// <returns>The drives to ask about again.</returns>
    /// <exception cref="IOException">The connection was closed.</exception>
    /// <exception cref="InvalidDataException">The reply is malformed.</exception>
    public async Task<ChangeReply> WaitForChangeAsync(IReadOnlyList<char> drives, CancellationToken cancellationToken)
    {
        uint id = unchecked(++_lastId);
        ChangeReply reply = Protocol.DecodeWaitReply(await AskAsync(Protocol.EncodeWaitRequest(id, drives), cancellationToken).ConfigureAwait(false), out uint answered);
        return answered == id ? reply : throw new InvalidDataException("The reply does not match the request.");
    }

    private async Task<byte[]> AskAsync(byte[] request, CancellationToken cancellationToken)
    {
        await _pipe.WriteAsync(request, cancellationToken).ConfigureAwait(false);
        return await Protocol.ReadMessageAsync(_pipe, cancellationToken).ConfigureAwait(false)
            ?? throw new EndOfStreamException("The service closed the connection.");
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _pipe.DisposeAsync();

    private static FolderSizeClient Verified(SafePipeHandle handle)
    {
        var pipe = new NamedPipeClientStream(PipeDirection.InOut, isAsync: true, isConnected: true, handle);
        try
        {
            // Only a process with administrator rights can give an object one of these owners.
            if (pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner
                || !(owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)))
            {
                throw new SecurityException("The pipe was not created by the service.");
            }

            return new FolderSizeClient(pipe);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafePipeHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [LibraryImport("kernel32.dll", EntryPoint = "WaitNamedPipeW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WaitNamedPipe(string name, uint timeout);
}
