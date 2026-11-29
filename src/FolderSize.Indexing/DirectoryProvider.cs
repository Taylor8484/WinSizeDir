// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using FolderSize.Indexing.Native;
using Microsoft.Win32.SafeHandles;

namespace FolderSize.Indexing;

/// <summary>Counters from one enumeration.</summary>
/// <param name="Directories">Directories enumerated, the root included.</param>
/// <param name="Calls">Successful <c>GetFileInformationByHandleEx</c> calls that returned entries.</param>
/// <param name="Entries">Entries delivered to the sink.</param>
/// <param name="Failures">Directories reported as failed.</param>
public readonly record struct DirectoryProviderStats(long Directories, long Calls, long Entries, long Failures);

/// <summary>
/// The documented directory provider (SPEC §5.1, ADR-001): walks a tree with
/// <c>GetFileInformationByHandleEx(FileIdExtdDirectoryInfo)</c> on read-only handles opened
/// with backup semantics. Children are opened by file identifier with <c>OpenFileById</c>,
/// so path length does not matter. Directory reparse points are reported and never
/// traversed. File data streams are never opened.
/// </summary>
public sealed class DirectoryProvider
{
    /// <summary>Smallest accepted buffer.</summary>
    public const int MinBufferSize = 4 * 1024;

    /// <summary>Largest accepted buffer.</summary>
    public const int MaxBufferSize = 4 * 1024 * 1024;

    private const uint DirectoryAccess = NativeMethods.FileListDirectory | NativeMethods.FileReadAttributes | NativeMethods.Synchronize;
    private const uint DirectoryFlags = NativeMethods.FileFlagBackupSemantics | NativeMethods.FileFlagOpenReparsePoint;

    private readonly byte[] _buffer;

    /// <summary>Creates a provider with a buffer of <paramref name="bufferSize"/> bytes.</summary>
    /// <param name="bufferSize">Bytes per directory query, from 4 KiB to 4 MiB.</param>
    public DirectoryProvider(int bufferSize = 64 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferSize, MinBufferSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bufferSize, MaxBufferSize);
        _buffer = new byte[bufferSize];
    }

    /// <summary>Enumerates the tree under <paramref name="rootPath"/> into <paramref name="sink"/>.</summary>
    /// <param name="rootPath">A directory path; it need not be a volume root.</param>
    /// <param name="sink">Receives the root, every entry and every failure.</param>
    /// <param name="cancellationToken">Checked once per directory.</param>
    /// <returns>Counters for the enumeration.</returns>
    public DirectoryProviderStats Enumerate(string rootPath, IIndexSink sink, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(rootPath);
        ArgumentNullException.ThrowIfNull(sink);

        using SafeFileHandle root = NativeMethods.CreateFile(
            rootPath, DirectoryAccess, NativeMethods.FileShareAll, 0, NativeMethods.OpenExisting, DirectoryFlags, 0);
        if (root.IsInvalid)
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), $"Cannot open the root directory '{rootPath}'.");
        }

        (FileId128 rootId, ulong volumeSerial) = QueryId(root);
        sink.OnRoot(rootId, volumeSerial);

        var visitor = new Visitor(sink);
        var stack = new Stack<(FileId128 Id, string Path)>();
        stack.Push((rootId, string.Empty));
        long directories = 0;
        long calls = 0;
        long failures = 0;

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (FileId128 id, string path) = stack.Pop();
            directories++;
            visitor.Begin(id, path);

            SafeFileHandle? opened = null;
            SafeFileHandle handle = root;
            if (id != rootId)
            {
                opened = OpenById(root, id);
                if (opened.IsInvalid)
                {
                    int error = Marshal.GetLastPInvokeError();
                    opened.Dispose();
                    sink.OnDirectoryFailure(id, path, error, "OpenFileById failed");
                    failures++;
                    continue;
                }

                handle = opened;
            }

            using (opened)
            {
                if (!ReadDirectory(handle, id, path, visitor, sink, ref calls))
                {
                    failures++;
                }
            }

            // Push in reverse so the walk visits children in the order the directory listed them.
            for (int i = visitor.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(visitor.Children[i]);
            }
        }

        return new DirectoryProviderStats(directories, calls, visitor.TotalEntries, failures);
    }

    /// <summary>Reads the identity of an open handle (<c>FileIdInfo</c>).</summary>
    /// <param name="handle">An open file or directory handle.</param>
    /// <returns>The 128-bit file identifier and the volume serial number.</returns>
    internal static unsafe (FileId128 Id, ulong VolumeSerial) QueryId(SafeFileHandle handle)
    {
        NativeMethods.FileIdInfoData info;
        if (!NativeMethods.GetFileInformationByHandleEx(handle, NativeMethods.FileIdInfo, &info, (uint)sizeof(NativeMethods.FileIdInfoData)))
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "FileIdInfo query failed.");
        }

        return (new FileId128(info.FileIdLow, info.FileIdHigh), info.VolumeSerialNumber);
    }

    /// <summary>Opens a file or directory by identifier for attribute reads only.</summary>
    /// <param name="volumeHint">Any handle on the same volume.</param>
    /// <param name="id">The file identifier.</param>
    /// <param name="access">Access mask; read-only rights only.</param>
    /// <returns>The handle; check <see cref="SafeHandle.IsInvalid"/>.</returns>
    internal static SafeFileHandle OpenById(SafeFileHandle volumeHint, FileId128 id, uint access = DirectoryAccess)
    {
        var descriptor = new NativeMethods.FileIdDescriptor
        {
            Size = 24,
            Type = NativeMethods.ExtendedFileIdType,
            ExtendedIdLow = id.Low,
            ExtendedIdHigh = id.High,
        };
        return NativeMethods.OpenFileById(volumeHint, descriptor, access, NativeMethods.FileShareAll, 0, DirectoryFlags);
    }

    private unsafe bool ReadDirectory(SafeFileHandle handle, FileId128 id, string path, Visitor visitor, IIndexSink sink, ref long calls)
    {
        fixed (byte* buffer = _buffer)
        {
            while (true)
            {
                if (!NativeMethods.GetFileInformationByHandleEx(handle, NativeMethods.FileIdExtdDirectoryInfo, buffer, (uint)_buffer.Length))
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (error == NativeMethods.ErrorNoMoreFiles)
                    {
                        return true;
                    }

                    sink.OnDirectoryFailure(id, path, error, "GetFileInformationByHandleEx(FileIdExtdDirectoryInfo) failed");
                    return false;
                }

                calls++;

                // The call reports no byte count for this class: entries chain through
                // NextEntryOffset and the last one has 0. The parser bounds every read by
                // the buffer length.
                DirectoryParseResult result = DirectoryInfoParser.Parse(_buffer, _buffer.Length, visitor);
                if (!result.IsValid)
                {
                    sink.OnDirectoryFailure(id, path, 0, $"malformed directory buffer at offset {result.ErrorOffset}: {result.Error}");
                    return false;
                }
            }
        }
    }

    private sealed class Visitor(IIndexSink sink) : IDirectoryEntryVisitor
    {
        private FileId128 _parent;
        private string _parentPath = string.Empty;

        public List<(FileId128 Id, string Path)> Children { get; } = [];

        public long TotalEntries { get; private set; }

        public void Begin(FileId128 parent, string parentPath)
        {
            _parent = parent;
            _parentPath = parentPath;
            Children.Clear();
        }

        public void OnEntry(in DirectoryEntry entry)
        {
            ReadOnlySpan<char> name = entry.Name;
            if (name is "." or "..")
            {
                return;
            }

            bool isReparse = (entry.Attributes & Win32FileAttributes.ReparsePoint) != 0;
            var record = new FsRecord
            {
                FileId = entry.FileId,
                ParentId = _parent,
                Name = name,
                Attributes = entry.Attributes,
                ReparseTag = isReparse ? entry.ReparseTag : 0,
                EndOfFile = entry.EndOfFile,
                AllocationSize = entry.AllocationSize,
            };
            sink.OnRecord(record);
            TotalEntries++;

            if (record.IsDirectory && !isReparse)
            {
                string childPath = _parentPath.Length == 0 ? new string(name) : string.Concat(_parentPath, "\\", name);
                Children.Add((entry.FileId, childPath));
            }
        }
    }
}
