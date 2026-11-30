// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using FolderSize.Indexing.Native;
using Microsoft.Win32.SafeHandles;

namespace FolderSize.Indexing;

/// <summary>The state of a volume's change journal (<c>USN_JOURNAL_DATA_V0</c>).</summary>
/// <param name="JournalId">Identity of this journal instance; a deleted and recreated journal has a new one.</param>
/// <param name="FirstUsn">First USN in the journal file.</param>
/// <param name="NextUsn">The USN the next record will get.</param>
/// <param name="LowestValidUsn">Records below this are gone.</param>
/// <param name="MaxUsn">Largest USN the journal can assign.</param>
/// <param name="MaximumSize">Configured maximum size in bytes.</param>
/// <param name="AllocationDelta">Configured allocation delta in bytes.</param>
public readonly record struct UsnJournalInfo(
    ulong JournalId, long FirstUsn, long NextUsn, long LowestValidUsn, long MaxUsn, ulong MaximumSize, ulong AllocationDelta);

/// <summary>Why a journal cannot be used.</summary>
public enum JournalProblem
{
    /// <summary>No journal is active on the volume: an administrator must create one; the indexer never does.</summary>
    NotActive,

    /// <summary>The journal is being deleted.</summary>
    DeleteInProgress,

    /// <summary>The requested records are gone: the journal wrapped or was truncated past the cursor.</summary>
    EntriesDeleted,

    /// <summary>The journal was deleted and recreated: its identity differs from the stored one.</summary>
    Reset,
}

/// <summary>A journal condition that stops incremental updates. The index must be treated as stale.</summary>
public sealed class JournalException : Exception
{
    /// <summary>Creates the exception.</summary>
    public JournalException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">What happened.</param>
    public JournalException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and cause.</summary>
    /// <param name="message">What happened.</param>
    /// <param name="innerException">The cause.</param>
    public JournalException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception for a journal problem.</summary>
    /// <param name="problem">The problem.</param>
    /// <param name="message">What happened.</param>
    public JournalException(JournalProblem problem, string message)
        : base(message) => Problem = problem;

    /// <summary>The problem.</summary>
    public JournalProblem Problem { get; }
}

/// <summary>
/// Read-only access to a volume's change journal: <c>FSCTL_QUERY_USN_JOURNAL</c> and
/// <c>FSCTL_READ_USN_JOURNAL</c> on a volume handle opened for read. A blocking read can be
/// cancelled from another thread with <see cref="CancelPendingRead"/>.
/// </summary>
public sealed class UsnJournal : IDisposable
{
    private const uint VolumeAccess = NativeMethods.FileReadData | NativeMethods.FileReadAttributes | NativeMethods.Synchronize;

    private readonly SafeFileHandle _volume;
    private readonly byte[] _buffer;
    private readonly Lock _readerLock = new();
    private IntPtr _readerThread;

    /// <summary>Opens the journal of the volume whose root is <paramref name="volumeRoot"/>.</summary>
    /// <param name="volumeRoot">Such as <c>R:\</c>.</param>
    /// <param name="bufferSize">Read buffer size in bytes.</param>
    public UsnJournal(string volumeRoot, int bufferSize = 256 * 1024)
    {
        ArgumentException.ThrowIfNullOrEmpty(volumeRoot);
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferSize, 4096);
        if (volumeRoot.Length != 3 || volumeRoot[1] != ':' || volumeRoot[2] != '\\')
        {
            throw new ArgumentException("Give a volume root such as R:\\.", nameof(volumeRoot));
        }

        string device = $@"\\.\{volumeRoot[..2]}";
        _volume = NativeMethods.CreateFile(device, VolumeAccess, NativeMethods.FileShareAll, 0, NativeMethods.OpenExisting, 0, 0);
        if (_volume.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            _volume.Dispose();
            throw new Win32Exception(error, $"Cannot open the volume '{device}'.");
        }

        _buffer = GC.AllocateUninitializedArray<byte>(bufferSize);
    }

    /// <summary>The journal's current state.</summary>
    /// <returns>The state.</returns>
    /// <exception cref="JournalException">No usable journal on the volume.</exception>
    public unsafe UsnJournalInfo Query()
    {
        byte* output = stackalloc byte[64];
        if (!NativeMethods.DeviceIoControl(_volume, NativeMethods.FsctlQueryUsnJournal, null, 0, output, 64, out uint returned, 0))
        {
            int error = Marshal.GetLastPInvokeError();
            throw error switch
            {
                NativeMethods.ErrorJournalNotActive => new JournalException(JournalProblem.NotActive, "No change journal is active on the volume; an administrator must create one."),
                NativeMethods.ErrorJournalDeleteInProgress => new JournalException(JournalProblem.DeleteInProgress, "The change journal is being deleted."),
                _ => new Win32Exception(error, $"FSCTL_QUERY_USN_JOURNAL failed with error {error}."),
            };
        }

        if (returned < 56)
        {
            throw new InvalidDataException($"FSCTL_QUERY_USN_JOURNAL returned {returned} bytes; expected at least 56.");
        }

        var span = new ReadOnlySpan<byte>(output, (int)returned);
        return new UsnJournalInfo(
            BitConverter.ToUInt64(span),
            BitConverter.ToInt64(span[8..]),
            BitConverter.ToInt64(span[16..]),
            BitConverter.ToInt64(span[24..]),
            BitConverter.ToInt64(span[32..]),
            BitConverter.ToUInt64(span[40..]),
            BitConverter.ToUInt64(span[48..]));
    }

    /// <summary>
    /// Reads records from <paramref name="startUsn"/>. With <paramref name="wait"/> false the call
    /// returns at once, possibly with no records; with true it blocks until at least one record
    /// exists or <see cref="CancelPendingRead"/> is called from another thread.
    /// </summary>
    /// <param name="journalId">The journal identity the cursor belongs to.</param>
    /// <param name="startUsn">Where to read from.</param>
    /// <param name="wait">Block until records arrive.</param>
    /// <param name="visitor">Receives the records.</param>
    /// <returns>The USN to read from next, and the record count; null when the read was cancelled.</returns>
    /// <exception cref="JournalException">The records are gone, or the journal is not usable.</exception>
    public unsafe UsnParseResult? Read(ulong journalId, long startUsn, bool wait, IUsnRecordVisitor visitor)
    {
        // READ_USN_JOURNAL_DATA_V0: StartUsn 0, ReasonMask 8, ReturnOnlyOnClose 12, Timeout 16
        // (seconds), BytesToWaitFor 24, UsnJournalID 32. Every reason, not only on close.
        byte* input = stackalloc byte[40];
        *(long*)input = startUsn;
        *(uint*)(input + 8) = 0xFFFF_FFFF;
        *(uint*)(input + 12) = 0;
        *(ulong*)(input + 16) = 0;
        *(ulong*)(input + 24) = wait ? 1UL : 0UL;
        *(ulong*)(input + 32) = journalId;

        bool ok;
        uint returned;
        int lastError = 0;
        if (wait)
        {
            lock (_readerLock)
            {
                _readerThread = NativeMethods.OpenThread(NativeMethods.ThreadTerminate, false, NativeMethods.GetCurrentThreadId());
            }
        }

        try
        {
            fixed (byte* output = _buffer)
            {
                ok = NativeMethods.DeviceIoControl(_volume, NativeMethods.FsctlReadUsnJournal, input, 40, output, (uint)_buffer.Length, out returned, 0);

                // Read the error now: closing the thread handle below would overwrite it.
                lastError = ok ? 0 : Marshal.GetLastPInvokeError();
            }
        }
        finally
        {
            if (wait)
            {
                lock (_readerLock)
                {
                    NativeMethods.CloseHandle(_readerThread);
                    _readerThread = 0;
                }
            }
        }

        if (!ok)
        {
            int error = lastError;
            throw error switch
            {
                NativeMethods.ErrorOperationAborted => new OperationCanceledException("The journal read was cancelled."),
                NativeMethods.ErrorJournalEntryDeleted => new JournalException(JournalProblem.EntriesDeleted, $"Journal records from USN {startUsn} are gone."),
                NativeMethods.ErrorJournalNotActive => new JournalException(JournalProblem.NotActive, "No change journal is active on the volume."),
                NativeMethods.ErrorJournalDeleteInProgress => new JournalException(JournalProblem.DeleteInProgress, "The change journal is being deleted."),
                _ => new Win32Exception(error, $"FSCTL_READ_USN_JOURNAL failed at USN {startUsn} with error {error}."),
            };
        }

        UsnParseResult result = UsnRecordParser.Parse(_buffer, (int)returned, visitor);
        return result.IsValid ? result : throw new InvalidDataException($"Malformed journal output at USN {startUsn}: {result.Error}");
    }

    /// <summary>Cancels a blocking <see cref="Read"/> running on another thread, if there is one.</summary>
    public void CancelPendingRead()
    {
        lock (_readerLock)
        {
            if (_readerThread != 0)
            {
                NativeMethods.CancelSynchronousIo(_readerThread);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose() => _volume.Dispose();
}
