// SPDX-License-Identifier: GPL-3.0-or-later

using System;

namespace FolderSize.Indexing;

/// <summary>
/// One directory entry: one (file, name) pair. A file with three hard links produces three
/// records with the same <see cref="FileId"/>. The record is a view into the provider's
/// buffer and is valid only during the sink call; a sink copies what it keeps.
/// </summary>
public readonly ref struct FsRecord
{
    /// <summary>Identity of the file or directory this entry names.</summary>
    public FileId128 FileId { get; init; }

    /// <summary>Identity of the directory that holds this entry.</summary>
    public FileId128 ParentId { get; init; }

    /// <summary>The entry's name, without a path.</summary>
    public ReadOnlySpan<char> Name { get; init; }

    /// <summary>Win32 file attributes from the directory entry.</summary>
    public uint Attributes { get; init; }

    /// <summary>Reparse tag, or 0 when the entry is not a reparse point.</summary>
    public uint ReparseTag { get; init; }

    /// <summary>Logical size (<c>EndOfFile</c>) from the directory entry copy.</summary>
    public long EndOfFile { get; init; }

    /// <summary>Allocated size from the directory entry copy.</summary>
    public long AllocationSize { get; init; }

    /// <summary>True when the entry is a directory (it may also be a reparse point).</summary>
    public bool IsDirectory => (Attributes & Win32FileAttributes.Directory) != 0;

    /// <summary>True when the entry is a reparse point.</summary>
    public bool IsReparsePoint => (Attributes & Win32FileAttributes.ReparsePoint) != 0;
}

/// <summary>The Win32 file attribute bits the indexer reads.</summary>
public static class Win32FileAttributes
{
    /// <summary><c>FILE_ATTRIBUTE_READONLY</c>.</summary>
    public const uint ReadOnly = 0x1;

    /// <summary><c>FILE_ATTRIBUTE_DIRECTORY</c>.</summary>
    public const uint Directory = 0x10;

    /// <summary><c>FILE_ATTRIBUTE_SPARSE_FILE</c>.</summary>
    public const uint SparseFile = 0x200;

    /// <summary><c>FILE_ATTRIBUTE_REPARSE_POINT</c>.</summary>
    public const uint ReparsePoint = 0x400;

    /// <summary><c>FILE_ATTRIBUTE_COMPRESSED</c>.</summary>
    public const uint Compressed = 0x800;
}

/// <summary>The reparse tags the accounting rules name.</summary>
public static class ReparseTags
{
    /// <summary><c>IO_REPARSE_TAG_MOUNT_POINT</c>: junctions and volume mount points.</summary>
    public const uint MountPoint = 0xA0000003;

    /// <summary><c>IO_REPARSE_TAG_SYMLINK</c>.</summary>
    public const uint Symlink = 0xA000000C;
}
