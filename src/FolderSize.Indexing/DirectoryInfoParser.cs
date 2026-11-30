// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace FolderSize.Indexing;

/// <summary>One entry of a <c>FILE_ID_EXTD_DIR_INFO</c> buffer, as a view into that buffer.</summary>
public readonly ref struct DirectoryEntry
{
    /// <summary>The entry's file identifier.</summary>
    public FileId128 FileId { get; init; }

    /// <summary>The entry's name.</summary>
    public ReadOnlySpan<char> Name { get; init; }

    /// <summary>Win32 file attributes.</summary>
    public uint Attributes { get; init; }

    /// <summary>Reparse tag; meaningful only when the reparse-point attribute is set.</summary>
    public uint ReparseTag { get; init; }

    /// <summary><c>EndOfFile</c> from the directory entry.</summary>
    public long EndOfFile { get; init; }

    /// <summary><c>AllocationSize</c> from the directory entry.</summary>
    public long AllocationSize { get; init; }
}

/// <summary>Receives the entries of one parsed buffer.</summary>
public interface IDirectoryEntryVisitor
{
    /// <summary>Called once per entry, "." and ".." included, in buffer order.</summary>
    /// <param name="entry">The entry; valid only during the call.</param>
    void OnEntry(in DirectoryEntry entry);
}

/// <summary>Outcome of parsing one buffer.</summary>
/// <param name="Entries">Entries delivered before parsing stopped.</param>
/// <param name="Error">Null when the whole buffer was valid; otherwise why parsing stopped.</param>
/// <param name="ErrorOffset">Byte offset of the entry that failed validation, or -1.</param>
public readonly record struct DirectoryParseResult(int Entries, string? Error, int ErrorOffset)
{
    /// <summary>True when every entry in the buffer was valid.</summary>
    public bool IsValid => Error is null;
}

/// <summary>
/// Parses the output of <c>GetFileInformationByHandleEx(FileIdExtdDirectoryInfo)</c>.
/// Every offset and length is checked against the bytes the call reported before it is
/// read; a malformed buffer stops parsing and is reported, never skipped silently.
/// </summary>
/// <remarks>
/// Layout of <c>FILE_ID_EXTD_DIR_INFO</c> (WinBase.h, Windows SDK 10.0.26100.0):
/// NextEntryOffset 0, FileIndex 4, four timestamps 8 to 39, EndOfFile 40, AllocationSize 48,
/// FileAttributes 56, FileNameLength 60 (bytes), EaSize 64, ReparsePointTag 68, FileId 72
/// (16 bytes), FileName 88.
/// </remarks>
public static class DirectoryInfoParser
{
    /// <summary>Byte offset of <c>FileName</c>, which is also the size of the fixed part.</summary>
    public const int HeaderSize = 88;

    /// <summary>Entries start on 8-byte boundaries (the structure holds LARGE_INTEGER fields).</summary>
    public const int EntryAlignment = 8;

    /// <summary>Longest name accepted, in UTF-16 code units (NTFS allows 255).</summary>
    public const int MaxNameChars = 255;

    private const int NextEntryOffsetField = 0;
    private const int EndOfFileField = 40;
    private const int AllocationSizeField = 48;
    private const int FileAttributesField = 56;
    private const int FileNameLengthField = 60;
    private const int ReparsePointTagField = 68;
    private const int FileIdField = 72;

    /// <summary>Parses the first <paramref name="validBytes"/> bytes of <paramref name="buffer"/>.</summary>
    /// <param name="buffer">The buffer passed to the call.</param>
    /// <param name="validBytes">How many bytes the call filled; the whole buffer for this class.</param>
    /// <param name="visitor">Receives each valid entry.</param>
    /// <returns>How many entries were delivered and whether the buffer was valid.</returns>
    public static DirectoryParseResult Parse(ReadOnlySpan<byte> buffer, int validBytes, IDirectoryEntryVisitor visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        if (validBytes < 0 || validBytes > buffer.Length)
        {
            return new DirectoryParseResult(0, "valid byte count outside the buffer", -1);
        }

        ReadOnlySpan<byte> data = buffer[..validBytes];
        int offset = 0;
        int entries = 0;
        while (true)
        {
            if (offset % EntryAlignment != 0)
            {
                return new DirectoryParseResult(entries, "entry is not 8-byte aligned", offset);
            }

            if ((long)offset + HeaderSize > data.Length)
            {
                return new DirectoryParseResult(entries, "entry header runs past the valid bytes", offset);
            }

            ReadOnlySpan<byte> header = data.Slice(offset, HeaderSize);
            uint next = BinaryPrimitives.ReadUInt32LittleEndian(header[NextEntryOffsetField..]);
            uint nameBytes = BinaryPrimitives.ReadUInt32LittleEndian(header[FileNameLengthField..]);
            if (nameBytes == 0 || nameBytes % 2 != 0 || nameBytes > MaxNameChars * 2)
            {
                return new DirectoryParseResult(entries, "invalid FileNameLength", offset);
            }

            long entryEnd = (long)offset + HeaderSize + nameBytes;
            if (entryEnd > data.Length)
            {
                return new DirectoryParseResult(entries, "file name runs past the valid bytes", offset);
            }

            if (next != 0 && (next < HeaderSize + nameBytes || (long)offset + next >= data.Length))
            {
                return new DirectoryParseResult(entries, "invalid NextEntryOffset", offset);
            }

            long endOfFile = BinaryPrimitives.ReadInt64LittleEndian(header[EndOfFileField..]);
            long allocationSize = BinaryPrimitives.ReadInt64LittleEndian(header[AllocationSizeField..]);
            if (endOfFile < 0 || allocationSize < 0)
            {
                return new DirectoryParseResult(entries, "negative size", offset);
            }

            ReadOnlySpan<byte> nameSpan = data.Slice(offset + HeaderSize, (int)nameBytes);
            var entry = new DirectoryEntry
            {
                FileId = FileId128.Read(header.Slice(FileIdField, FileId128.Size)),
                Name = MemoryMarshal.Cast<byte, char>(nameSpan),
                Attributes = BinaryPrimitives.ReadUInt32LittleEndian(header[FileAttributesField..]),
                ReparseTag = BinaryPrimitives.ReadUInt32LittleEndian(header[ReparsePointTagField..]),
                EndOfFile = endOfFile,
                AllocationSize = allocationSize,
            };
            visitor.OnEntry(entry);
            entries++;

            if (next == 0)
            {
                return new DirectoryParseResult(entries, null, -1);
            }

            offset = checked(offset + (int)next);
        }
    }
}
