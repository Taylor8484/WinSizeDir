// SPDX-License-Identifier: GPL-3.0-or-later

using System;

namespace FolderSize.Indexing;

/// <summary>
/// Receives the output of a provider. Calls arrive on the provider's thread, in the
/// provider's order. A sink copies anything it keeps out of the records it is given.
/// </summary>
public interface IIndexSink
{
    /// <summary>Called once, before any record, with the identity of the enumeration root.</summary>
    /// <param name="rootId">File identifier of the root directory.</param>
    /// <param name="volumeSerialNumber">64-bit serial number of the volume holding the root.</param>
    void OnRoot(FileId128 rootId, ulong volumeSerialNumber);

    /// <summary>Called once per directory entry ("." and ".." excluded).</summary>
    /// <param name="record">The entry; valid only during the call.</param>
    void OnRecord(in FsRecord record);

    /// <summary>
    /// A directory could not be enumerated completely. Records already delivered for it
    /// stand; its totals and those of its ancestors are incomplete.
    /// </summary>
    /// <param name="directoryId">The directory that failed.</param>
    /// <param name="relativePath">Its path relative to the root, for reporting.</param>
    /// <param name="win32Error">The Win32 error, or 0 for a malformed buffer.</param>
    /// <param name="detail">What failed.</param>
    void OnDirectoryFailure(FileId128 directoryId, ReadOnlySpan<char> relativePath, int win32Error, string detail);
}

/// <summary>Discards everything; measures enumeration alone.</summary>
public sealed class NullSink : IIndexSink
{
    /// <inheritdoc />
    public void OnRoot(FileId128 rootId, ulong volumeSerialNumber)
    {
    }

    /// <inheritdoc />
    public void OnRecord(in FsRecord record)
    {
    }

    /// <inheritdoc />
    public void OnDirectoryFailure(FileId128 directoryId, ReadOnlySpan<char> relativePath, int win32Error, string detail)
    {
    }
}

/// <summary>Counts records and bytes; allocates nothing per record.</summary>
public sealed class CountingSink : IIndexSink
{
    /// <summary>Entries that are directories (reparse points included).</summary>
    public long Directories { get; private set; }

    /// <summary>Entries that are not directories.</summary>
    public long Files { get; private set; }

    /// <summary>Entries that are reparse points.</summary>
    public long ReparsePoints { get; private set; }

    /// <summary>Sum of <c>EndOfFile</c> over non-directory entries, before accounting rules.</summary>
    public long RawFileBytes { get; private set; }

    /// <summary>Directories reported as failed.</summary>
    public long Failures { get; private set; }

    /// <inheritdoc />
    public void OnRoot(FileId128 rootId, ulong volumeSerialNumber)
    {
    }

    /// <inheritdoc />
    public void OnRecord(in FsRecord record)
    {
        if (record.IsReparsePoint)
        {
            ReparsePoints++;
        }

        if (record.IsDirectory)
        {
            Directories++;
        }
        else
        {
            Files++;
            RawFileBytes = checked(RawFileBytes + record.EndOfFile);
        }
    }

    /// <inheritdoc />
    public void OnDirectoryFailure(FileId128 directoryId, ReadOnlySpan<char> relativePath, int win32Error, string detail) =>
        Failures++;
}
