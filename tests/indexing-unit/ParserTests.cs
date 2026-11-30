// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

using FolderSize.Tests.Shared;

namespace FolderSize.Indexing.Tests;

/// <summary>Tests for <see cref="DirectoryInfoParser"/> on synthetic buffers.</summary>
internal static class ParserTests
{
    public static IEnumerable<(string, Action)> All()
    {
        yield return (nameof(ParsesChainedEntries), ParsesChainedEntries);
        yield return (nameof(RejectsHeaderPastEnd), RejectsHeaderPastEnd);
        yield return (nameof(RejectsBadNameLength), RejectsBadNameLength);
        yield return (nameof(RejectsNameRunningPastEnd), RejectsNameRunningPastEnd);
        yield return (nameof(RejectsNextOffsetInsideEntry), RejectsNextOffsetInsideEntry);
        yield return (nameof(RejectsNextOffsetPastEnd), RejectsNextOffsetPastEnd);
        yield return (nameof(RejectsMisalignedNextOffset), RejectsMisalignedNextOffset);
        yield return (nameof(RejectsNegativeSizes), RejectsNegativeSizes);
        yield return (nameof(RejectsValidBytesOutsideBuffer), RejectsValidBytesOutsideBuffer);
        yield return (nameof(FileIdRoundTrips), FileIdRoundTrips);
    }

    /// <summary>Writes one FILE_ID_EXTD_DIR_INFO entry at <paramref name="offset"/>; returns its padded size.</summary>
    internal static int WriteEntry(
        Span<byte> buffer, int offset, string name, long endOfFile, long allocation, uint attributes, uint tag, FileId128 id, uint next = 0)
    {
        Span<byte> e = buffer[offset..];
        BinaryPrimitives.WriteUInt32LittleEndian(e, next);
        BinaryPrimitives.WriteInt64LittleEndian(e[40..], endOfFile);
        BinaryPrimitives.WriteInt64LittleEndian(e[48..], allocation);
        BinaryPrimitives.WriteUInt32LittleEndian(e[56..], attributes);
        byte[] nameBytes = Encoding.Unicode.GetBytes(name);
        BinaryPrimitives.WriteUInt32LittleEndian(e[60..], (uint)nameBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(e[68..], tag);
        id.Write(e.Slice(72, 16));
        nameBytes.CopyTo(e[88..]);
        int size = DirectoryInfoParser.HeaderSize + nameBytes.Length;
        return (size + 7) & ~7;
    }

    private sealed class Collector : IDirectoryEntryVisitor
    {
        public List<(string Name, long Eof, long Alloc, uint Attr, uint Tag, FileId128 Id)> Entries { get; } = [];

        public void OnEntry(in DirectoryEntry entry) =>
            Entries.Add((new string(entry.Name), entry.EndOfFile, entry.AllocationSize, entry.Attributes, entry.ReparseTag, entry.FileId));
    }

    private static void ParsesChainedEntries()
    {
        var buffer = new byte[1024];
        var id1 = new FileId128(0x0001_0000_0000_0005, 0);
        var id2 = new FileId128(0x0002_0000_0000_0009, 0xFFEE);
        int first = WriteEntry(buffer, 0, "a.bin", 1000, 4096, 0x20, 0, id1);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, (uint)first);
        WriteEntry(buffer, first, "Long name é", 0, 0, Win32FileAttributes.Directory | Win32FileAttributes.ReparsePoint, ReparseTags.MountPoint, id2);

        var collector = new Collector();
        DirectoryParseResult result = DirectoryInfoParser.Parse(buffer, buffer.Length, collector);
        Check.True(result.IsValid);
        Check.Equal(2, result.Entries);
        Check.Equal("a.bin", collector.Entries[0].Name);
        Check.Equal(1000L, collector.Entries[0].Eof);
        Check.Equal(4096L, collector.Entries[0].Alloc);
        Check.Equal(id1, collector.Entries[0].Id);
        Check.Equal("Long name é", collector.Entries[1].Name);
        Check.Equal(ReparseTags.MountPoint, collector.Entries[1].Tag);
        Check.Equal(id2, collector.Entries[1].Id);
    }

    private static DirectoryParseResult ParseOne(Action<byte[]> corrupt, int length = 256)
    {
        var buffer = new byte[length];
        WriteEntry(buffer, 0, "x", 1, 1, 0x20, 0, new FileId128(1, 0));
        corrupt(buffer);
        return DirectoryInfoParser.Parse(buffer, buffer.Length, new Collector());
    }

    private static void RejectsHeaderPastEnd()
    {
        DirectoryParseResult result = DirectoryInfoParser.Parse(new byte[DirectoryInfoParser.HeaderSize - 1], DirectoryInfoParser.HeaderSize - 1, new Collector());
        Check.True(!result.IsValid);
        Check.Equal(0, result.Entries);
    }

    private static void RejectsBadNameLength()
    {
        Check.True(!ParseOne(b => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(60), 0)).IsValid);
        Check.True(!ParseOne(b => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(60), 3)).IsValid);
        Check.True(!ParseOne(b => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(60), 512), 4096).IsValid);
    }

    private static void RejectsNameRunningPastEnd() =>
        Check.True(!ParseOne(b => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(60), 200)).IsValid);

    private static void RejectsNextOffsetInsideEntry() =>
        Check.True(!ParseOne(b => BinaryPrimitives.WriteUInt32LittleEndian(b, 8)).IsValid);

    private static void RejectsNextOffsetPastEnd()
    {
        DirectoryParseResult result = ParseOne(b => BinaryPrimitives.WriteUInt32LittleEndian(b, 256));
        Check.True(!result.IsValid);
        Check.Equal(0, result.Entries);
    }

    private static void RejectsMisalignedNextOffset()
    {
        // Next entry at 100: inside the buffer and past the first entry, but not 8-aligned.
        DirectoryParseResult result = ParseOne(b => BinaryPrimitives.WriteUInt32LittleEndian(b, 100));
        Check.True(!result.IsValid);
        Check.Equal(1, result.Entries);
        Check.Equal(100, result.ErrorOffset);
    }

    private static void RejectsNegativeSizes()
    {
        Check.True(!ParseOne(b => BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(40), -1)).IsValid);
        Check.True(!ParseOne(b => BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(48), long.MinValue)).IsValid);
    }

    private static void RejectsValidBytesOutsideBuffer()
    {
        Check.True(!DirectoryInfoParser.Parse(new byte[128], 129, new Collector()).IsValid);
        Check.True(!DirectoryInfoParser.Parse(new byte[128], -1, new Collector()).IsValid);
    }

    private static void FileIdRoundTrips()
    {
        var id = new FileId128(0x0123_4567_89AB_CDEF, 0xFEDC_BA98_7654_3210);
        Span<byte> bytes = stackalloc byte[16];
        id.Write(bytes);
        Check.Equal(id, FileId128.Read(bytes));
        Check.Equal("FEDCBA98765432100123456789ABCDEF", id.ToString());
        Check.Throws<ArgumentException>(() => FileId128.Read(new byte[15]));
    }
}
