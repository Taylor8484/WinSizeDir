// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Buffers.Binary;

namespace FolderSize.Indexing;

/// <summary>One change journal record, as a view into the read buffer. It carries no size: the journal says what changed, never by how much (SPEC §7).</summary>
public readonly ref struct UsnRecord
{
    /// <summary>The changed file or directory.</summary>
    public ulong FileReference { get; init; }

    /// <summary>The directory that held the name the record is about.</summary>
    public ulong ParentFileReference { get; init; }

    /// <summary>This record's USN.</summary>
    public long Usn { get; init; }

    /// <summary><c>USN_REASON_*</c> flags.</summary>
    public uint Reason { get; init; }

    /// <summary>Win32 attributes at the time of the record.</summary>
    public uint FileAttributes { get; init; }

    /// <summary>The name the record is about (diagnostics only; the index does not need it).</summary>
    public ReadOnlySpan<char> Name { get; init; }
}

/// <summary>Receives the records of one read.</summary>
public interface IUsnRecordVisitor
{
    /// <summary>Called once per record, in USN order.</summary>
    /// <param name="record">The record; valid only during the call.</param>
    void OnRecord(in UsnRecord record);
}

/// <summary>Outcome of parsing one <c>FSCTL_READ_USN_JOURNAL</c> output buffer.</summary>
/// <param name="NextUsn">The USN to start the next read at (the first 8 bytes of the output).</param>
/// <param name="Records">Records delivered.</param>
/// <param name="Error">Null when the buffer was valid; otherwise why parsing stopped.</param>
public readonly record struct UsnParseResult(long NextUsn, int Records, string? Error)
{
    /// <summary>True when every record was valid.</summary>
    public bool IsValid => Error is null;
}

/// <summary>
/// Parses <c>FSCTL_READ_USN_JOURNAL</c> output: an 8-byte next USN followed by
/// <c>USN_RECORD_V2</c> records. Every length and offset is checked against the bytes the
/// call returned; a malformed record stops parsing and is reported, never skipped.
/// </summary>
/// <remarks>
/// <c>USN_RECORD_V2</c> (winioctl.h, Windows SDK 10.0.26100.0): RecordLength 0, MajorVersion 4,
/// MinorVersion 6, FileReferenceNumber 8, ParentFileReferenceNumber 16, Usn 24, TimeStamp 32,
/// Reason 40, SourceInfo 44, SecurityId 48, FileAttributes 52, FileNameLength 56,
/// FileNameOffset 58, FileName 60. A read with <c>READ_USN_JOURNAL_DATA_V0</c> returns version 2
/// records only; any other major version is rejected.
/// </remarks>
public static class UsnRecordParser
{
    /// <summary>Fixed part of <c>USN_RECORD_V2</c>.</summary>
    public const int RecordV2FixedSize = 60;

    /// <summary>The record version this parser accepts.</summary>
    public const ushort SupportedMajorVersion = 2;

    /// <summary>Parses <paramref name="bytesReturned"/> bytes of output.</summary>
    /// <param name="buffer">The output buffer.</param>
    /// <param name="bytesReturned">The byte count <c>DeviceIoControl</c> returned.</param>
    /// <param name="visitor">Receives each valid record.</param>
    /// <returns>The next USN and how many records were valid.</returns>
    public static UsnParseResult Parse(ReadOnlySpan<byte> buffer, int bytesReturned, IUsnRecordVisitor visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        if (bytesReturned < 8 || bytesReturned > buffer.Length)
        {
            return new UsnParseResult(0, 0, "byte count shorter than the next-USN field or longer than the buffer");
        }

        ReadOnlySpan<byte> data = buffer[..bytesReturned];
        long next = BinaryPrimitives.ReadInt64LittleEndian(data);
        int offset = 8;
        int count = 0;
        while (offset < data.Length)
        {
            if (data.Length - offset < RecordV2FixedSize)
            {
                return new UsnParseResult(next, count, "record header runs past the returned bytes");
            }

            ReadOnlySpan<byte> r = data[offset..];
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(r);
            ushort major = BinaryPrimitives.ReadUInt16LittleEndian(r[4..]);
            if (length < RecordV2FixedSize || length > (uint)r.Length || length % 8 != 0)
            {
                return new UsnParseResult(next, count, "invalid RecordLength");
            }

            if (major != SupportedMajorVersion)
            {
                return new UsnParseResult(next, count, "unsupported record version");
            }

            ushort nameLength = BinaryPrimitives.ReadUInt16LittleEndian(r[56..]);
            ushort nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(r[58..]);
            if (nameLength % 2 != 0 || nameOffset < RecordV2FixedSize || nameOffset + nameLength > length)
            {
                return new UsnParseResult(next, count, "file name outside the record");
            }

            long usn = BinaryPrimitives.ReadInt64LittleEndian(r[24..]);
            if (usn < 0)
            {
                return new UsnParseResult(next, count, "negative USN");
            }

            visitor.OnRecord(new UsnRecord
            {
                FileReference = BinaryPrimitives.ReadUInt64LittleEndian(r[8..]),
                ParentFileReference = BinaryPrimitives.ReadUInt64LittleEndian(r[16..]),
                Usn = usn,
                Reason = BinaryPrimitives.ReadUInt32LittleEndian(r[40..]),
                FileAttributes = BinaryPrimitives.ReadUInt32LittleEndian(r[52..]),
                Name = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(r.Slice(nameOffset, nameLength)),
            });
            count++;
            offset = checked(offset + (int)length);
        }

        return new UsnParseResult(next, count, null);
    }
}
