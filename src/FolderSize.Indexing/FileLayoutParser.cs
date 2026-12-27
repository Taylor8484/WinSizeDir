// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace FolderSize.Indexing;

/// <summary>One name of a file in <c>FSCTL_QUERY_FILE_LAYOUT</c> output.</summary>
public readonly ref struct LayoutName
{
    /// <summary><c>FILE_LAYOUT_NAME_ENTRY.Flags</c>: <see cref="FileLayoutParser.NamePrimary"/>, <see cref="FileLayoutParser.NameDos"/>.</summary>
    public uint Flags { get; init; }

    /// <summary>File reference of the directory holding this name.</summary>
    public ulong ParentFileReference { get; init; }

    /// <summary>The name.</summary>
    public ReadOnlySpan<char> Name { get; init; }

    /// <summary>
    /// True for an 8.3 alias that is only an alias (DOS flag without the primary flag): it is
    /// not another directory entry and must not be counted (SPEC §6).
    /// </summary>
    public bool IsDosAliasOnly => (Flags & FileLayoutParser.NameDos) != 0 && (Flags & FileLayoutParser.NamePrimary) == 0;
}

/// <summary>One stream of a file in <c>FSCTL_QUERY_FILE_LAYOUT</c> output.</summary>
public readonly ref struct LayoutStreamEntry
{
    /// <summary><c>STREAM_LAYOUT_ENTRY.Flags</c>.</summary>
    public uint Flags { get; init; }

    /// <summary>NTFS attribute type code, such as <see cref="FileLayoutParser.AttributeData"/>.</summary>
    public uint AttributeTypeCode { get; init; }

    /// <summary>Allocated bytes.</summary>
    public long AllocationSize { get; init; }

    /// <summary>Logical length.</summary>
    public long EndOfFile { get; init; }

    /// <summary>The stream identifier as returned: empty for the unnamed data stream.</summary>
    public ReadOnlySpan<char> Identifier { get; init; }
}

/// <summary>Receives the files of one parsed buffer.</summary>
public interface IFileLayoutVisitor
{
    /// <summary>Called when a file entry begins.</summary>
    /// <param name="fileReference">64-bit file reference (record number and sequence number).</param>
    /// <param name="attributes">Win32 file attributes.</param>
    void BeginFile(ulong fileReference, uint attributes);

    /// <summary>Called for each name of the current file, in buffer order.</summary>
    /// <param name="name">The name; valid only during the call.</param>
    void OnName(in LayoutName name);

    /// <summary>Called for each stream of the current file, in buffer order.</summary>
    /// <param name="stream">The stream; valid only during the call.</param>
    void OnStream(in LayoutStreamEntry stream);

    /// <summary>Called when the current file entry is complete.</summary>
    void EndFile();
}

/// <summary>Outcome of parsing one output buffer.</summary>
/// <param name="Files">File entries delivered completely.</param>
/// <param name="Error">Null when the buffer was valid; otherwise why parsing stopped.</param>
/// <param name="ErrorOffset">Byte offset where validation failed, or -1.</param>
public readonly record struct LayoutParseResult(int Files, string? Error, int ErrorOffset)
{
    /// <summary>True when the whole buffer was valid.</summary>
    public bool IsValid => Error is null;
}

/// <summary>
/// Parses the output of <c>FSCTL_QUERY_FILE_LAYOUT</c>. Every offset, count and length is
/// checked against the byte count the call returned before it is read; a malformed buffer
/// stops parsing and is reported. A file entry is delivered only when all of its names and
/// streams were valid.
/// </summary>
/// <remarks>
/// Layouts from winioctl.h, Windows SDK 10.0.26100.0:
/// <c>QUERY_FILE_LAYOUT_OUTPUT</c> FileEntryCount 0, FirstFileOffset 4, Flags 8, Reserved 12 (16 bytes).
/// <c>FILE_LAYOUT_ENTRY</c> Version 0, NextFileOffset 4, Flags 8, FileAttributes 12,
/// FileReferenceNumber 16, FirstNameOffset 24, FirstStreamOffset 28, ExtraInfoOffset 32,
/// ExtraInfoLength 36 (40 bytes); offsets are relative to the entry.
/// <c>FILE_LAYOUT_NAME_ENTRY</c> NextNameOffset 0, Flags 4, ParentFileReferenceNumber 8,
/// FileNameLength 16, Reserved 20, FileName 24; NextNameOffset is relative to the name entry.
/// <c>STREAM_LAYOUT_ENTRY</c> Version 0, NextStreamOffset 4, Flags 8, ExtentInformationOffset 12,
/// AllocationSize 16, EndOfFile 24, StreamInformationOffset 32, AttributeTypeCode 36,
/// AttributeFlags 40, StreamIdentifierLength 44, StreamIdentifier 48; NextStreamOffset is
/// relative to the stream entry.
/// </remarks>
public static class FileLayoutParser
{
    /// <summary><c>FILE_LAYOUT_NAME_ENTRY_PRIMARY</c>.</summary>
    public const uint NamePrimary = 0x1;

    /// <summary><c>FILE_LAYOUT_NAME_ENTRY_DOS</c>.</summary>
    public const uint NameDos = 0x2;

    /// <summary>NTFS <c>$DATA</c> attribute type code.</summary>
    public const uint AttributeData = 0x80;

    /// <summary>Size of <c>QUERY_FILE_LAYOUT_OUTPUT</c>.</summary>
    public const int OutputHeaderSize = 16;

    /// <summary>Size of <c>FILE_LAYOUT_ENTRY</c> (version 1).</summary>
    public const int FileEntrySize = 40;

    /// <summary>Fixed part of <c>FILE_LAYOUT_NAME_ENTRY</c>.</summary>
    public const int NameEntrySize = 24;

    /// <summary>Fixed part of <c>STREAM_LAYOUT_ENTRY</c>.</summary>
    public const int StreamEntrySize = 48;

    /// <summary>The only <c>FILE_LAYOUT_ENTRY</c> version this parser accepts.</summary>
    public const uint FileEntryVersion = 1;

    private const int MaxNameBytes = 255 * 2;

    /// <summary>Parses <paramref name="bytesReturned"/> bytes of output.</summary>
    /// <param name="buffer">The output buffer.</param>
    /// <param name="bytesReturned">The byte count <c>DeviceIoControl</c> returned.</param>
    /// <param name="visitor">Receives each valid file.</param>
    /// <returns>How many files were delivered, and whether the buffer was valid.</returns>
    public static LayoutParseResult Parse(ReadOnlySpan<byte> buffer, int bytesReturned, IFileLayoutVisitor visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        if (bytesReturned < OutputHeaderSize || bytesReturned > buffer.Length)
        {
            return new LayoutParseResult(0, "byte count shorter than the output header or longer than the buffer", -1);
        }

        ReadOnlySpan<byte> data = buffer[..bytesReturned];
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data);
        uint first = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        if (count == 0)
        {
            return new LayoutParseResult(0, null, -1);
        }

        if (first < OutputHeaderSize || first > (uint)data.Length)
        {
            return new LayoutParseResult(0, "invalid FirstFileOffset", 4);
        }

        int offset = (int)first;
        for (uint i = 0; i < count; i++)
        {
            if (!Fits(data, offset, FileEntrySize))
            {
                return new LayoutParseResult((int)i, "file entry runs past the returned bytes", offset);
            }

            ReadOnlySpan<byte> entry = data[offset..];
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(entry);
            if (version != FileEntryVersion)
            {
                return new LayoutParseResult((int)i, "unsupported FILE_LAYOUT_ENTRY version", offset);
            }

            uint next = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
            uint attributes = BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
            ulong reference = BinaryPrimitives.ReadUInt64LittleEndian(entry[16..]);
            uint firstName = BinaryPrimitives.ReadUInt32LittleEndian(entry[24..]);
            uint firstStream = BinaryPrimitives.ReadUInt32LittleEndian(entry[28..]);

            // Validate the whole entry before delivering any part of it.
            string? error = WalkNames(data, offset, firstName, null) ?? WalkStreams(data, offset, firstStream, null);
            if (error is not null)
            {
                return new LayoutParseResult((int)i, error, offset);
            }

            visitor.BeginFile(reference, attributes);
            WalkNames(data, offset, firstName, visitor);
            WalkStreams(data, offset, firstStream, visitor);
            visitor.EndFile();

            bool last = i + 1 == count;
            if (last)
            {
                return next == 0 ? new LayoutParseResult((int)count, null, -1)
                    : new LayoutParseResult((int)count, "last entry has a NextFileOffset", offset);
            }

            if (next < FileEntrySize || (long)offset + next >= data.Length)
            {
                return new LayoutParseResult((int)i + 1, "invalid NextFileOffset", offset);
            }

            offset += (int)next;
        }

        return new LayoutParseResult((int)count, null, -1);
    }

    private static bool Fits(ReadOnlySpan<byte> data, long offset, long length) =>
        offset >= 0 && length >= 0 && offset + length <= data.Length;

    private static string? WalkNames(ReadOnlySpan<byte> data, int fileOffset, uint firstName, IFileLayoutVisitor? visitor)
    {
        if (firstName == 0)
        {
            return null;
        }

        // No count limit: every step moves forward by at least one entry and must stay inside
        // the returned bytes, so a chain cannot loop and its length is bounded by the buffer.
        long position = (long)fileOffset + firstName;
        while (true)
        {
            if (!Fits(data, position, NameEntrySize))
            {
                return "name entry runs past the returned bytes";
            }

            ReadOnlySpan<byte> name = data[(int)position..];
            uint next = BinaryPrimitives.ReadUInt32LittleEndian(name);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(name[16..]);
            if (length == 0 || length % 2 != 0 || length > MaxNameBytes || !Fits(data, position + NameEntrySize, length))
            {
                return "invalid FileNameLength";
            }

            if (visitor is not null)
            {
                visitor.OnName(new LayoutName
                {
                    Flags = BinaryPrimitives.ReadUInt32LittleEndian(name[4..]),
                    ParentFileReference = BinaryPrimitives.ReadUInt64LittleEndian(name[8..]),
                    Name = MemoryMarshal.Cast<byte, char>(name.Slice(NameEntrySize, (int)length)),
                });
            }

            if (next == 0)
            {
                return null;
            }

            if (next < NameEntrySize + length)
            {
                return "invalid NextNameOffset";
            }

            position += next;
        }
    }

    private static string? WalkStreams(ReadOnlySpan<byte> data, int fileOffset, uint firstStream, IFileLayoutVisitor? visitor)
    {
        if (firstStream == 0)
        {
            return null;
        }

        // No count limit, for the same reason as names. A file can legitimately carry thousands
        // of named streams, and one such file must not make the whole buffer count as malformed.
        long position = (long)fileOffset + firstStream;
        while (true)
        {
            if (!Fits(data, position, StreamEntrySize))
            {
                return "stream entry runs past the returned bytes";
            }

            ReadOnlySpan<byte> stream = data[(int)position..];
            uint next = BinaryPrimitives.ReadUInt32LittleEndian(stream[4..]);
            long allocation = BinaryPrimitives.ReadInt64LittleEndian(stream[16..]);
            long endOfFile = BinaryPrimitives.ReadInt64LittleEndian(stream[24..]);
            uint idLength = BinaryPrimitives.ReadUInt32LittleEndian(stream[44..]);
            if (allocation < 0 || endOfFile < 0)
            {
                return "negative stream size";
            }

            if (idLength % 2 != 0 || idLength > 2 * MaxNameBytes || !Fits(data, position + StreamEntrySize, idLength))
            {
                return "invalid StreamIdentifierLength";
            }

            if (visitor is not null)
            {
                visitor.OnStream(new LayoutStreamEntry
                {
                    Flags = BinaryPrimitives.ReadUInt32LittleEndian(stream[8..]),
                    AttributeTypeCode = BinaryPrimitives.ReadUInt32LittleEndian(stream[36..]),
                    AllocationSize = allocation,
                    EndOfFile = endOfFile,
                    Identifier = MemoryMarshal.Cast<byte, char>(stream.Slice(StreamEntrySize, (int)idLength)),
                });
            }

            if (next == 0)
            {
                return null;
            }

            if (next < StreamEntrySize + idLength)
            {
                return "invalid NextStreamOffset";
            }

            position += next;
        }
    }
}
