// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using FolderSize.Tests.Shared;

namespace FolderSize.Indexing.Tests;

/// <summary>Tests for <see cref="UsnRecordParser"/> on synthetic buffers.</summary>
internal static class UsnRecordParserTests
{
    public static IEnumerable<(string, Action)> All()
    {
        yield return (nameof(ParsesNextUsnAndRecords), ParsesNextUsnAndRecords);
        yield return (nameof(EmptyReadIsValid), EmptyReadIsValid);
        yield return (nameof(RejectsShortBuffers), RejectsShortBuffers);
        yield return (nameof(RejectsBadRecordLength), RejectsBadRecordLength);
        yield return (nameof(RejectsOtherVersions), RejectsOtherVersions);
        yield return (nameof(RejectsNameOutsideRecord), RejectsNameOutsideRecord);
        yield return (nameof(RejectsNegativeUsn), RejectsNegativeUsn);
    }

    private sealed class Collector : IUsnRecordVisitor
    {
        public List<(ulong File, ulong Parent, long Usn, uint Reason, string Name)> Records { get; } = [];

        public void OnRecord(in UsnRecord record) =>
            Records.Add((record.FileReference, record.ParentFileReference, record.Usn, record.Reason, new string(record.Name)));
    }

    /// <summary>Writes a USN_RECORD_V2 at <paramref name="offset"/>; returns its length.</summary>
    private static int Write(byte[] b, int offset, ulong file, ulong parent, long usn, uint reason, string name, ushort major = 2)
    {
        byte[] n = Encoding.Unicode.GetBytes(name);
        int length = (UsnRecordParser.RecordV2FixedSize + n.Length + 7) & ~7;
        Span<byte> r = b.AsSpan(offset);
        BinaryPrimitives.WriteUInt32LittleEndian(r, (uint)length);
        BinaryPrimitives.WriteUInt16LittleEndian(r[4..], major);
        BinaryPrimitives.WriteUInt64LittleEndian(r[8..], file);
        BinaryPrimitives.WriteUInt64LittleEndian(r[16..], parent);
        BinaryPrimitives.WriteInt64LittleEndian(r[24..], usn);
        BinaryPrimitives.WriteUInt32LittleEndian(r[40..], reason);
        BinaryPrimitives.WriteUInt16LittleEndian(r[56..], (ushort)n.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(r[58..], UsnRecordParser.RecordV2FixedSize);
        n.CopyTo(r[60..]);
        return length;
    }

    private static (byte[] Buffer, int Used) TwoRecords()
    {
        var b = new byte[512];
        BinaryPrimitives.WriteInt64LittleEndian(b, 9000);
        int used = 8;
        used += Write(b, used, 0x0001_0000_0000_0040, 0x0005_0000_0000_0005, 8000, 0x100, "a.bin");
        used += Write(b, used, 0x0002_0000_0000_0041, 0x0001_0000_0000_0040, 8100, 0x8000_0002, "long name.txt");
        return (b, used);
    }

    private static void ParsesNextUsnAndRecords()
    {
        (byte[] b, int used) = TwoRecords();
        var c = new Collector();
        UsnParseResult r = UsnRecordParser.Parse(b, used, c);
        Check.True(r.IsValid);
        Check.Equal(9000L, r.NextUsn);
        Check.Equal(2, r.Records);
        Check.Equal((0x0001_0000_0000_0040UL, 0x0005_0000_0000_0005UL, 8000L, 0x100u, "a.bin"), c.Records[0]);
        Check.Equal("long name.txt", c.Records[1].Name);
        Check.Equal(0x8000_0002u, c.Records[1].Reason);
    }

    private static void EmptyReadIsValid()
    {
        var b = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b, 42);
        UsnParseResult r = UsnRecordParser.Parse(b, 8, new Collector());
        Check.True(r.IsValid);
        Check.Equal(42L, r.NextUsn);
        Check.Equal(0, r.Records);
    }

    private static void RejectsShortBuffers()
    {
        Check.True(!UsnRecordParser.Parse(new byte[8], 7, new Collector()).IsValid);
        Check.True(!UsnRecordParser.Parse(new byte[8], 9, new Collector()).IsValid);
        (byte[] b, int used) = TwoRecords();
        Check.True(!UsnRecordParser.Parse(b, used - 4, new Collector()).IsValid);
    }

    private static void RejectsBadRecordLength()
    {
        (byte[] b, int used) = TwoRecords();
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), 20);
        Check.True(!UsnRecordParser.Parse(b, used, new Collector()).IsValid);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), 81);
        Check.True(!UsnRecordParser.Parse(b, used, new Collector()).IsValid);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), 4096);
        Check.True(!UsnRecordParser.Parse(b, used, new Collector()).IsValid);
    }

    private static void RejectsOtherVersions()
    {
        var b = new byte[256];
        int used = 8 + Write(b, 8, 1, 5, 10, 0, "x", major: 3);
        var c = new Collector();
        Check.True(!UsnRecordParser.Parse(b, used, c).IsValid);
        Check.Equal(0, c.Records.Count);
    }

    private static void RejectsNameOutsideRecord()
    {
        (byte[] b, int used) = TwoRecords();
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(8 + 56), 200);
        UsnParseResult r = UsnRecordParser.Parse(b, used, new Collector());
        Check.True(!r.IsValid);
        Check.Equal(0, r.Records);
    }

    private static void RejectsNegativeUsn()
    {
        (byte[] b, int used) = TwoRecords();
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(8 + 24), -1);
        Check.True(!UsnRecordParser.Parse(b, used, new Collector()).IsValid);
    }
}
