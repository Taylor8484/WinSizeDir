// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

using FolderSize.Tests.Shared;

namespace FolderSize.Indexing.Tests;

/// <summary>Tests for <see cref="FileLayoutParser"/> on synthetic buffers.</summary>
internal static class FileLayoutParserTests
{
    public static IEnumerable<(string, Action)> All()
    {
        yield return (nameof(ParsesFilesNamesAndStreams), ParsesFilesNamesAndStreams);
        yield return (nameof(EmptyOutputIsValid), EmptyOutputIsValid);
        yield return (nameof(RejectsShortOrOversizedByteCount), RejectsShortOrOversizedByteCount);
        yield return (nameof(RejectsBadFirstFileOffset), RejectsBadFirstFileOffset);
        yield return (nameof(RejectsUnknownVersion), RejectsUnknownVersion);
        yield return (nameof(RejectsNameRunningPastEnd), RejectsNameRunningPastEnd);
        yield return (nameof(RejectsCyclicNameChain), RejectsCyclicNameChain);
        yield return (nameof(RejectsNegativeStreamSize), RejectsNegativeStreamSize);
        yield return (nameof(RejectsCountBeyondChain), RejectsCountBeyondChain);
        yield return (nameof(DeliversNothingFromAMalformedEntry), DeliversNothingFromAMalformedEntry);
        yield return (nameof(DosAliasFlags), DosAliasFlags);
        yield return (nameof(AcceptsThousandsOfStreamsOnOneFile), AcceptsThousandsOfStreamsOnOneFile);
    }

    private sealed class Collector : IFileLayoutVisitor
    {
        public List<string> Events { get; } = [];

        public void BeginFile(ulong fileReference, uint attributes) => Events.Add($"file {fileReference:X} {attributes:X}");

        public void OnName(in LayoutName name) => Events.Add($"name {new string(name.Name)} parent {name.ParentFileReference:X} flags {name.Flags}");

        public void OnStream(in LayoutStreamEntry stream) =>
            Events.Add($"stream {stream.AttributeTypeCode:X} eof {stream.EndOfFile} alloc {stream.AllocationSize} id '{new string(stream.Identifier)}'");

        public void EndFile() => Events.Add("end");
    }

    private sealed class Builder
    {
        private readonly byte[] _buffer;
        private int _used = FileLayoutParser.OutputHeaderSize;
        private int _lastFile = -1;
        private int _count;

        public Builder(int size = 4096) => _buffer = new byte[size];

        public byte[] Buffer => _buffer;

        public int Used => _used;

        /// <summary>Appends a file with the given names and streams; returns the entry offset.</summary>
        public int AddFile(ulong reference, uint attributes, (string Name, ulong Parent, uint Flags)[] names, (uint Type, long Eof, long Alloc, string Id)[] streams)
        {
            int entry = Align(_used);
            if (_lastFile >= 0)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_lastFile + 4), (uint)(entry - _lastFile));
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(4), (uint)entry);
            }

            Span<byte> e = _buffer.AsSpan(entry);
            BinaryPrimitives.WriteUInt32LittleEndian(e, 1);
            BinaryPrimitives.WriteUInt32LittleEndian(e[12..], attributes);
            BinaryPrimitives.WriteUInt64LittleEndian(e[16..], reference);
            int position = entry + FileLayoutParser.FileEntrySize;

            int previous = -1;
            foreach ((string name, ulong parent, uint flags) in names)
            {
                position = Align(position);
                if (previous < 0)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(e[24..], (uint)(position - entry));
                }
                else
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(previous), (uint)(position - previous));
                }

                byte[] bytes = Encoding.Unicode.GetBytes(name);
                Span<byte> n = _buffer.AsSpan(position);
                BinaryPrimitives.WriteUInt32LittleEndian(n[4..], flags);
                BinaryPrimitives.WriteUInt64LittleEndian(n[8..], parent);
                BinaryPrimitives.WriteUInt32LittleEndian(n[16..], (uint)bytes.Length);
                bytes.CopyTo(n[24..]);
                previous = position;
                position += FileLayoutParser.NameEntrySize + bytes.Length;
            }

            previous = -1;
            foreach ((uint type, long eof, long alloc, string id) in streams)
            {
                position = Align(position);
                if (previous < 0)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(e[28..], (uint)(position - entry));
                }
                else
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(previous + 4), (uint)(position - previous));
                }

                byte[] bytes = Encoding.Unicode.GetBytes(id);
                Span<byte> s = _buffer.AsSpan(position);
                BinaryPrimitives.WriteUInt32LittleEndian(s, 2);
                BinaryPrimitives.WriteInt64LittleEndian(s[16..], alloc);
                BinaryPrimitives.WriteInt64LittleEndian(s[24..], eof);
                BinaryPrimitives.WriteUInt32LittleEndian(s[36..], type);
                BinaryPrimitives.WriteUInt32LittleEndian(s[44..], (uint)bytes.Length);
                bytes.CopyTo(s[48..]);
                previous = position;
                position += FileLayoutParser.StreamEntrySize + bytes.Length;
            }

            _used = position;
            _lastFile = entry;
            _count++;
            BinaryPrimitives.WriteUInt32LittleEndian(_buffer, (uint)_count);
            return entry;
        }

        private static int Align(int value) => (value + 7) & ~7;
    }

    private static Builder TwoFiles()
    {
        var b = new Builder();
        b.AddFile(0x0001_0000_0000_0040, 0x20, [("a.bin", 0x0005_0000_0000_0005, FileLayoutParser.NamePrimary), ("A~1.BIN", 0x0005_0000_0000_0005, FileLayoutParser.NameDos)],
            [(FileLayoutParser.AttributeData, 1000, 4096, string.Empty), (FileLayoutParser.AttributeData, 7000, 8192, "extra")]);
        b.AddFile(0x0002_0000_0000_0041, 0x10, [("dir", 0x0005_0000_0000_0005, FileLayoutParser.NamePrimary | FileLayoutParser.NameDos)], [(0x90, 0, 0, "$I30")]);
        return b;
    }

    private static void ParsesFilesNamesAndStreams()
    {
        Builder b = TwoFiles();
        var c = new Collector();
        LayoutParseResult r = FileLayoutParser.Parse(b.Buffer, b.Used, c);
        Check.True(r.IsValid);
        Check.Equal(2, r.Files);
        Check.Equal("file 1000000000040 20", c.Events[0]);
        Check.Equal("name a.bin parent 5000000000005 flags 1", c.Events[1]);
        Check.Equal("name A~1.BIN parent 5000000000005 flags 2", c.Events[2]);
        Check.Equal("stream 80 eof 1000 alloc 4096 id ''", c.Events[3]);
        Check.Equal("stream 80 eof 7000 alloc 8192 id 'extra'", c.Events[4]);
        Check.Equal("end", c.Events[5]);
        Check.Equal("name dir parent 5000000000005 flags 3", c.Events[7]);
    }

    private static void EmptyOutputIsValid()
    {
        var buffer = new byte[16];
        Check.True(FileLayoutParser.Parse(buffer, 16, new Collector()).IsValid);
    }

    private static void RejectsShortOrOversizedByteCount()
    {
        Check.True(!FileLayoutParser.Parse(new byte[16], 15, new Collector()).IsValid);
        Check.True(!FileLayoutParser.Parse(new byte[16], 17, new Collector()).IsValid);
    }

    private static void RejectsBadFirstFileOffset()
    {
        Builder b = TwoFiles();
        BinaryPrimitives.WriteUInt32LittleEndian(b.Buffer.AsSpan(4), 8);
        Check.True(!FileLayoutParser.Parse(b.Buffer, b.Used, new Collector()).IsValid);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Buffer.AsSpan(4), (uint)b.Used + 1);
        Check.True(!FileLayoutParser.Parse(b.Buffer, b.Used, new Collector()).IsValid);
    }

    private static void RejectsUnknownVersion()
    {
        var b = new Builder();
        int entry = b.AddFile(0x40, 0x20, [("a", 5, 1)], []);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Buffer.AsSpan(entry), 2);
        LayoutParseResult r = FileLayoutParser.Parse(b.Buffer, b.Used, new Collector());
        Check.True(!r.IsValid);
        Check.Equal(0, r.Files);
    }

    private static void RejectsNameRunningPastEnd()
    {
        var b = new Builder();
        int entry = b.AddFile(0x40, 0x20, [("abc", 5, 1)], []);
        int name = entry + (int)BinaryPrimitives.ReadUInt32LittleEndian(b.Buffer.AsSpan(entry + 24));
        BinaryPrimitives.WriteUInt32LittleEndian(b.Buffer.AsSpan(name + 16), 200);
        Check.True(!FileLayoutParser.Parse(b.Buffer, b.Used, new Collector()).IsValid);
    }

    private static void RejectsCyclicNameChain()
    {
        var b = new Builder();
        int entry = b.AddFile(0x40, 0x20, [("a", 5, 1), ("b", 5, 1)], []);
        int first = entry + (int)BinaryPrimitives.ReadUInt32LittleEndian(b.Buffer.AsSpan(entry + 24));
        int second = first + (int)BinaryPrimitives.ReadUInt32LittleEndian(b.Buffer.AsSpan(first));

        // Point the second name back at the first: offsets are unsigned, so this is a huge
        // forward offset that runs past the buffer, or, if it wrapped, a loop. Both must stop.
        BinaryPrimitives.WriteUInt32LittleEndian(b.Buffer.AsSpan(second), unchecked((uint)(first - second)));
        Check.True(!FileLayoutParser.Parse(b.Buffer, b.Used, new Collector()).IsValid);

        // A self-referencing name entry is rejected because its offset is below its own size.
        BinaryPrimitives.WriteUInt32LittleEndian(b.Buffer.AsSpan(second), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Buffer.AsSpan(first), 0 + 1);
        Check.True(!FileLayoutParser.Parse(b.Buffer, b.Used, new Collector()).IsValid);
    }

    private static void RejectsNegativeStreamSize()
    {
        var b = new Builder();
        int entry = b.AddFile(0x40, 0x20, [("a", 5, 1)], [(FileLayoutParser.AttributeData, 10, 0, string.Empty)]);
        int stream = entry + (int)BinaryPrimitives.ReadUInt32LittleEndian(b.Buffer.AsSpan(entry + 28));
        BinaryPrimitives.WriteInt64LittleEndian(b.Buffer.AsSpan(stream + 24), -1);
        Check.True(!FileLayoutParser.Parse(b.Buffer, b.Used, new Collector()).IsValid);
    }

    private static void RejectsCountBeyondChain()
    {
        Builder b = TwoFiles();
        BinaryPrimitives.WriteUInt32LittleEndian(b.Buffer, 3);
        LayoutParseResult r = FileLayoutParser.Parse(b.Buffer, b.Used, new Collector());
        Check.True(!r.IsValid);
        Check.Equal(2, r.Files);
    }

    private static void DeliversNothingFromAMalformedEntry()
    {
        var b = new Builder();
        int entry = b.AddFile(0x40, 0x20, [("a", 5, 1)], [(FileLayoutParser.AttributeData, 10, 0, string.Empty)]);
        int stream = entry + (int)BinaryPrimitives.ReadUInt32LittleEndian(b.Buffer.AsSpan(entry + 28));
        BinaryPrimitives.WriteUInt32LittleEndian(b.Buffer.AsSpan(stream + 44), 3);
        var c = new Collector();
        Check.True(!FileLayoutParser.Parse(b.Buffer, b.Used, c).IsValid);
        Check.Equal(0, c.Events.Count);
    }

    private static void AcceptsThousandsOfStreamsOnOneFile()
    {
        // A file with more named streams than any fixed chain limit is still one valid entry,
        // and the file after it is still delivered.
        const int Streams = 6000;
        var streams = new (uint Type, long Eof, long Alloc, string Id)[Streams];
        streams[0] = (FileLayoutParser.AttributeData, 1000, 4096, string.Empty);
        for (int i = 1; i < Streams; i++)
        {
            streams[i] = (FileLayoutParser.AttributeData, 1, 0, "s");
        }

        var b = new Builder(512 * 1024);
        b.AddFile(0x40, 0x20, [("many.bin", 5, FileLayoutParser.NamePrimary)], streams);
        b.AddFile(0x41, 0x20, [("next.bin", 5, FileLayoutParser.NamePrimary)], []);
        var c = new Collector();
        LayoutParseResult r = FileLayoutParser.Parse(b.Buffer, b.Used, c);
        Check.True(r.IsValid);
        Check.Equal(2, r.Files);
        Check.Equal(1 + 1 + Streams + 1 + 3, c.Events.Count);
        Check.Equal("name next.bin parent 5 flags 1", c.Events[^2]);
    }

    private static void DosAliasFlags()
    {
        Check.True(new LayoutName { Flags = FileLayoutParser.NameDos }.IsDosAliasOnly);
        Check.True(!new LayoutName { Flags = FileLayoutParser.NameDos | FileLayoutParser.NamePrimary }.IsDosAliasOnly);
        Check.True(!new LayoutName { Flags = FileLayoutParser.NamePrimary }.IsDosAliasOnly);
        Check.True(!new LayoutName { Flags = 0 }.IsDosAliasOnly);
    }
}
