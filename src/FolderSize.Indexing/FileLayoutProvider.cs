// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using FolderSize.Indexing.Native;
using Microsoft.Win32.SafeHandles;

namespace FolderSize.Indexing;

/// <summary>Counters from one file layout enumeration.</summary>
/// <param name="Calls">Successful <c>DeviceIoControl</c> calls.</param>
/// <param name="Files">File entries parsed.</param>
/// <param name="Entries">Records delivered to the sink.</param>
/// <param name="DosAliasesSkipped">Names that were only an 8.3 alias.</param>
/// <param name="MetadataSkipped">File entries skipped as NTFS metadata (records 0 to 15 except the root, and everything under them).</param>
/// <param name="FilesWithNamedStreams">Files with at least one named <c>$DATA</c> stream.</param>
/// <param name="NamedStreamBytes">Logical bytes in named <c>$DATA</c> streams (excluded from logical totals); stops at the largest value.</param>
/// <param name="ReparseTagLookups">Per-file reparse tag queries.</param>
/// <param name="ReparseTagFailures">Reparse tag queries that failed; those entries carry tag 0 and are classified as "other reparse point".</param>
/// <param name="BufferGrowths">Times the output buffer was too small and was doubled.</param>
public readonly record struct FileLayoutStats(
    long Calls, long Files, long Entries, long DosAliasesSkipped, long MetadataSkipped,
    long FilesWithNamedStreams, long NamedStreamBytes, long ReparseTagLookups, long ReparseTagFailures, long BufferGrowths);

/// <summary>The volume does not support the file layout query; the caller falls back to <see cref="DirectoryProvider"/>.</summary>
public sealed class FileLayoutUnsupportedException : Exception
{
    /// <summary>Creates the exception.</summary>
    public FileLayoutUnsupportedException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">What failed.</param>
    public FileLayoutUnsupportedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and cause.</summary>
    /// <param name="message">What failed.</param>
    /// <param name="innerException">The Win32 error.</param>
    public FileLayoutUnsupportedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The gated accelerator of SPEC §5.2 (ADR-001): enumerates a whole NTFS volume in MFT order
/// with <c>FSCTL_QUERY_FILE_LAYOUT</c> on a read-only volume handle. Requests names, streams and
/// streams with no clusters allocated (so resident files report their data stream), never
/// extents. Delivers one record per directory entry, like <see cref="DirectoryProvider"/>:
/// DOS-only aliases are skipped, NTFS metadata records are skipped, sizes come from the file
/// record's unnamed <c>$DATA</c> stream. Records arrive in MFT order, so a child can arrive
/// before its parent.
/// </summary>
/// <remarks>
/// Microsoft documents this control code in the driver kit; its user-mode use is not covered
/// by a support statement (assessment, ADR-001). Every buffer is parsed by <see cref="FileLayoutParser"/>.
/// </remarks>
public sealed class FileLayoutProvider
{
    /// <summary>Default output buffer.</summary>
    public const int DefaultBufferSize = 1024 * 1024;

    /// <summary>Largest output buffer the provider will grow to.</summary>
    public const int MaxBufferSize = 16 * 1024 * 1024;

    private const uint DefaultVolumeAccess = NativeMethods.FileReadData | NativeMethods.FileReadAttributes | NativeMethods.Synchronize;
    private const uint RootAccess = NativeMethods.FileListDirectory | NativeMethods.FileReadAttributes | NativeMethods.Synchronize;
    private const uint DirectoryFlags = NativeMethods.FileFlagBackupSemantics | NativeMethods.FileFlagOpenReparsePoint;

    private readonly int _initialBufferSize;
    private readonly uint _volumeAccess;
    private readonly bool _extraInfo;

    /// <summary>Creates a provider.</summary>
    /// <param name="bufferSize">Initial output buffer, 64 KiB to 16 MiB.</param>
    /// <param name="volumeAccess">Access mask for the volume handle; read-only rights only. Exposed to measure the minimum.</param>
    /// <param name="includeExtraInfo">Also request <c>FILE_LAYOUT_INFO_ENTRY</c> (timestamps, security ID, USN).</param>
    public FileLayoutProvider(int bufferSize = DefaultBufferSize, uint volumeAccess = DefaultVolumeAccess, bool includeExtraInfo = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferSize, 64 * 1024);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bufferSize, MaxBufferSize);
        if ((volumeAccess & ~(NativeMethods.FileReadData | NativeMethods.FileReadAttributes | NativeMethods.Synchronize | 0x0008u /* FILE_READ_EA */)) != 0)
        {
            throw new ArgumentException("Only read access rights are allowed.", nameof(volumeAccess));
        }

        _initialBufferSize = bufferSize;
        _volumeAccess = volumeAccess;
        _extraInfo = includeExtraInfo;
    }

    /// <summary>Enumerates every file on the volume whose root is <paramref name="volumeRoot"/>.</summary>
    /// <param name="volumeRoot">The volume root with a drive letter, such as <c>R:\</c>.</param>
    /// <param name="sink">Receives the root and every entry.</param>
    /// <param name="cancellationToken">Checked once per call.</param>
    /// <returns>Counters for the enumeration.</returns>
    /// <exception cref="FileLayoutUnsupportedException">The volume or handle does not support the query.</exception>
    public FileLayoutStats Enumerate(string volumeRoot, IIndexSink sink, CancellationToken cancellationToken) =>
        Run(volumeRoot, [], sink, cancellationToken);

    /// <summary>
    /// Re-reads the current state of specific files (the re-query of SPEC §5.3) with the
    /// file-reference filter (<c>QUERY_FILE_LAYOUT_FILTER_TYPE_FILEID</c>, one inclusive range
    /// per file). Each returned file delivers all of its names, with their parents.
    /// </summary>
    /// <param name="volumeRoot">The volume root, such as <c>R:\</c>.</param>
    /// <param name="fileReferences">64-bit file references to read.</param>
    /// <param name="sink">Receives the root and the entries of every file found.</param>
    /// <param name="cancellationToken">Checked once per call.</param>
    /// <returns>Counters; <see cref="FileLayoutStats.Files"/> is how many of the files were returned.</returns>
    public FileLayoutStats Requery(string volumeRoot, ReadOnlySpan<ulong> fileReferences, IIndexSink sink, CancellationToken cancellationToken)
    {
        if (fileReferences.IsEmpty)
        {
            throw new ArgumentException("At least one file reference is required.", nameof(fileReferences));
        }

        return Run(volumeRoot, fileReferences, sink, cancellationToken);
    }

    private unsafe FileLayoutStats Run(string volumeRoot, ReadOnlySpan<ulong> filter, IIndexSink sink, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(volumeRoot);
        ArgumentNullException.ThrowIfNull(sink);
        if (volumeRoot.Length != 3 || volumeRoot[1] != ':' || volumeRoot[2] != '\\')
        {
            throw new ArgumentException("Give a volume root such as R:\\.", nameof(volumeRoot));
        }

        using SafeFileHandle root = NativeMethods.CreateFile(volumeRoot, RootAccess, NativeMethods.FileShareAll, 0, NativeMethods.OpenExisting, DirectoryFlags, 0);
        if (root.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Cannot open the volume root '{volumeRoot}'.");
        }

        (FileId128 rootId, ulong serial) = DirectoryProvider.QueryId(root);
        string device = $@"\\.\{volumeRoot[..2]}";
        using SafeFileHandle volume = NativeMethods.CreateFile(device, _volumeAccess, NativeMethods.FileShareAll, 0, NativeMethods.OpenExisting, 0, 0);
        if (volume.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Cannot open the volume '{device}'.");
        }

        sink.OnRoot(rootId, serial);
        var visitor = new Visitor(sink, root, rootId.Low);

        uint flags = NativeMethods.QueryFileLayoutIncludeNames | NativeMethods.QueryFileLayoutIncludeStreams
            | NativeMethods.QueryFileLayoutIncludeStreamsWithNoClustersAllocated
            | (_extraInfo ? NativeMethods.QueryFileLayoutIncludeExtraInfo : 0);

        // QUERY_FILE_LAYOUT_INPUT: FilterEntryCount 0, Flags 4, FilterType 8, Reserved 12,
        // then FILE_REFERENCE_RANGE entries of 16 bytes (start, end, inclusive) from 16.
        int inputSize = checked(16 + (Math.Max(1, filter.Length) * 16));
        byte[] inputBytes = new byte[inputSize];
        if (!filter.IsEmpty)
        {
            BitConverter.TryWriteBytes(inputBytes.AsSpan(0), (uint)filter.Length);
            BitConverter.TryWriteBytes(inputBytes.AsSpan(8), 2u); // QUERY_FILE_LAYOUT_FILTER_TYPE_FILEID
            for (int i = 0; i < filter.Length; i++)
            {
                BitConverter.TryWriteBytes(inputBytes.AsSpan(16 + (i * 16)), filter[i]);
                BitConverter.TryWriteBytes(inputBytes.AsSpan(24 + (i * 16)), filter[i]);
            }
        }

        BitConverter.TryWriteBytes(inputBytes.AsSpan(4), flags | NativeMethods.QueryFileLayoutRestart);

        byte[] buffer = GC.AllocateUninitializedArray<byte>(_initialBufferSize);
        long calls = 0;
        long growths = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool ok;
            uint returned;
            fixed (byte* input = inputBytes)
            fixed (byte* output = buffer)
            {
                ok = NativeMethods.DeviceIoControl(volume, NativeMethods.FsctlQueryFileLayout, input, (uint)inputBytes.Length, output, (uint)buffer.Length, out returned, 0);
            }

            if (!ok)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error == NativeMethods.ErrorHandleEof)
                {
                    break;
                }

                if ((error == NativeMethods.ErrorInsufficientBuffer || error == NativeMethods.ErrorMoreData) && buffer.Length < MaxBufferSize)
                {
                    buffer = GC.AllocateUninitializedArray<byte>(buffer.Length * 2);
                    growths++;
                    continue;
                }

                // Unsupported device request, not supported, invalid parameter and anything
                // else: report it; the caller decides whether to fall back. Never a partial
                // result presented as complete.
                throw new FileLayoutUnsupportedException(
                    $"FSCTL_QUERY_FILE_LAYOUT failed after {calls} calls with error {error}.", new Win32Exception(error));
            }

            calls++;
            BitConverter.TryWriteBytes(inputBytes.AsSpan(4), flags); // Continue from the handle's position.
            LayoutParseResult result = FileLayoutParser.Parse(buffer, (int)returned, visitor);
            if (!result.IsValid)
            {
                throw new InvalidOperationException($"Malformed FSCTL_QUERY_FILE_LAYOUT output at offset {result.ErrorOffset} in call {calls}: {result.Error}");
            }
        }

        return new FileLayoutStats(calls, visitor.Files, visitor.Entries, visitor.DosAliases, visitor.Metadata,
            visitor.FilesWithNamedStreams, visitor.NamedStreamBytes, visitor.TagLookups, visitor.TagFailures, growths);
    }

    private sealed class Visitor(IIndexSink sink, SafeFileHandle volumeHint, ulong rootReference) : IFileLayoutVisitor
    {
        // NTFS reserves file records 0 to 15 for metadata; record 5 is the root directory.
        private const ulong RecordMask = 0x0000_FFFF_FFFF_FFFF;
        private const ulong FirstUserRecord = 16;

        private readonly List<(int Start, int Length, uint Flags, ulong Parent)> _names = [];
        private readonly HashSet<ulong> _skippedDirectories = [];
        private char[] _nameChars = new char[4096];
        private int _nameUsed;
        private ulong _reference;
        private uint _attributes;
        private long _dataEndOfFile;
        private long _dataAllocation;
        private bool _hasNamedStream;

        public long Files { get; private set; }

        public long Entries { get; private set; }

        public long DosAliases { get; private set; }

        public long Metadata { get; private set; }

        public long FilesWithNamedStreams { get; private set; }

        public long NamedStreamBytes { get; private set; }

        public long TagLookups { get; private set; }

        public long TagFailures { get; private set; }

        public void BeginFile(ulong fileReference, uint attributes)
        {
            _reference = fileReference;
            _attributes = attributes;
            _names.Clear();
            _nameUsed = 0;
            _dataEndOfFile = 0;
            _dataAllocation = 0;
            _hasNamedStream = false;
        }

        public void OnName(in LayoutName name)
        {
            if (name.IsDosAliasOnly)
            {
                DosAliases++;
                return;
            }

            if (_nameUsed + name.Name.Length > _nameChars.Length)
            {
                Array.Resize(ref _nameChars, Math.Max(_nameChars.Length * 2, _nameUsed + name.Name.Length));
            }

            name.Name.CopyTo(_nameChars.AsSpan(_nameUsed));
            _names.Add((_nameUsed, name.Name.Length, name.Flags, name.ParentFileReference));
            _nameUsed += name.Name.Length;
        }

        public void OnStream(in LayoutStreamEntry stream)
        {
            if (stream.AttributeTypeCode != FileLayoutParser.AttributeData)
            {
                return;
            }

            // The unnamed data stream has an empty identifier, or the identifier "::$DATA";
            // a named stream carries its name. Both forms are accepted for the unnamed one.
            ReadOnlySpan<char> id = stream.Identifier;
            if (id.IsEmpty || id is "::$DATA")
            {
                _dataEndOfFile = stream.EndOfFile;
                _dataAllocation = stream.AllocationSize;
            }
            else
            {
                _hasNamedStream = true;

                // A diagnostic only, so it stops at the largest value: sparse streams claiming
                // huge sizes must not end the enumeration.
                NamedStreamBytes = stream.EndOfFile > long.MaxValue - NamedStreamBytes ? long.MaxValue : NamedStreamBytes + stream.EndOfFile;
            }
        }

        public void EndFile()
        {
            Files++;
            ulong record = _reference & RecordMask;
            bool isRoot = _reference == rootReference;
            bool isDirectory = (_attributes & Win32FileAttributes.Directory) != 0;
            if (!isRoot && (record < FirstUserRecord || AllParentsSkipped()))
            {
                Metadata++;
                if (isDirectory)
                {
                    _skippedDirectories.Add(_reference);
                }

                return;
            }

            if (isRoot)
            {
                return; // The root's own name (".", parent itself) is not an entry of the tree.
            }

            if (_hasNamedStream)
            {
                FilesWithNamedStreams++;
            }

            uint tag = 0;
            if ((_attributes & Win32FileAttributes.ReparsePoint) != 0)
            {
                tag = LookUpReparseTag(new FileId128(_reference, 0));
            }

            foreach ((int start, int length, uint _, ulong parent) in _names)
            {
                if (_skippedDirectories.Contains(parent))
                {
                    continue;
                }

                sink.OnRecord(new FsRecord
                {
                    FileId = new FileId128(_reference, 0),
                    ParentId = new FileId128(parent, 0),
                    Name = _nameChars.AsSpan(start, length),
                    Attributes = _attributes,
                    ReparseTag = tag,
                    EndOfFile = isDirectory ? 0 : _dataEndOfFile,
                    AllocationSize = isDirectory ? 0 : _dataAllocation,
                });
                Entries++;
            }
        }

        private bool AllParentsSkipped()
        {
            if (_names.Count == 0)
            {
                return false;
            }

            foreach ((int _, int _, uint _, ulong parent) in _names)
            {
                if (!_skippedDirectories.Contains(parent))
                {
                    return false;
                }
            }

            return true;
        }

        // The layout output has a reparse attribute flag but no tag; the few reparse points
        // are queried individually (FileAttributeTagInfo) to classify them (SPEC §6).
        private unsafe uint LookUpReparseTag(FileId128 id)
        {
            TagLookups++;
            using SafeFileHandle handle = DirectoryProvider.OpenById(volumeHint, id, NativeMethods.FileReadAttributes | NativeMethods.Synchronize);
            NativeMethods.FileAttributeTagInfoData info;
            if (handle.IsInvalid
                || !NativeMethods.GetFileInformationByHandleEx(handle, NativeMethods.FileAttributeTagInfo, &info, (uint)sizeof(NativeMethods.FileAttributeTagInfoData)))
            {
                TagFailures++;
                return 0;
            }

            return info.ReparseTag;
        }
    }
}
