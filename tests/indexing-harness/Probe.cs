// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using FolderSize.Indexing;
using Microsoft.Win32.SafeHandles;

namespace FolderSize.IndexingHarness;

/// <summary>
/// Prints the raw <c>FSCTL_QUERY_FILE_LAYOUT</c> entries (names with flags, streams with
/// attribute type, sizes and identifier) of files whose names contain <c>--match</c>, so the
/// provider's interpretation of the output can be checked against the fixture by eye.
/// Read-only: one volume handle, the same request the provider makes.
/// </summary>
internal static partial class Probe
{
    public static unsafe int Run(string volumeRoot, string match)
    {
        Privileges.Enable(Privileges.Backup, out _);
        using SafeFileHandle volume = CreateFile($@"\\.\{volumeRoot[..2]}", 0x0010_0081, 7, 0, 3, 0, 0);
        if (volume.IsInvalid)
        {
            Console.WriteLine($"open failed: {Marshal.GetLastPInvokeError()}");
            return 4;
        }

        var visitor = new Printer(match);
        byte* input = stackalloc byte[32];
        new Span<byte>(input, 32).Clear();
        *(uint*)(input + 4) = 0x2u | 0x4u | 0x20u | 0x1u;
        byte[] buffer = new byte[1024 * 1024];
        int calls = 0;
        while (true)
        {
            uint returned;
            bool ok;
            fixed (byte* output = buffer)
            {
                ok = DeviceIoControl(volume, (9u << 16) | (157u << 2) | 3u, input, 32, output, (uint)buffer.Length, out returned, 0);
            }

            if (!ok)
            {
                int error = Marshal.GetLastPInvokeError();
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"stopped after {calls} calls with error {error} ({(error == 38 ? "end of file" : "failure")})"));
                return error == 38 ? 0 : 4;
            }

            calls++;
            *(uint*)(input + 4) = 0x2u | 0x4u | 0x20u;
            LayoutParseResult r = FileLayoutParser.Parse(buffer, (int)returned, visitor);
            if (!r.IsValid)
            {
                Console.WriteLine($"malformed at {r.ErrorOffset}: {r.Error}");
                return 5;
            }
        }
    }

    private sealed class Printer(string match) : IFileLayoutVisitor
    {
        private readonly List<string> _lines = [];
        private bool _matched;
        private ulong _reference;
        private uint _attributes;

        public void BeginFile(ulong fileReference, uint attributes)
        {
            _lines.Clear();
            _matched = match.Length == 0 && (fileReference & 0xFFFF_FFFF_FFFF) < 40;
            _reference = fileReference;
            _attributes = attributes;
        }

        public void OnName(in LayoutName name)
        {
            string text = new(name.Name);
            _matched |= match.Length > 0 && text.Contains(match, StringComparison.OrdinalIgnoreCase);
            _lines.Add(string.Create(CultureInfo.InvariantCulture, $"    name '{text}' parent {name.ParentFileReference:X16} flags {name.Flags}"));
        }

        public void OnStream(in LayoutStreamEntry stream) =>
            _lines.Add(string.Create(CultureInfo.InvariantCulture, $"    stream type 0x{stream.AttributeTypeCode:X} flags 0x{stream.Flags:X} eof {stream.EndOfFile} alloc {stream.AllocationSize} id '{new string(stream.Identifier)}'"));

        public void EndFile()
        {
            if (_matched)
            {
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  file {_reference:X16} attributes 0x{_attributes:X}"));
                _lines.ForEach(Console.WriteLine);
            }
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool DeviceIoControl(SafeFileHandle device, uint code, void* input, uint inputSize, void* output, uint outputSize, out uint returned, IntPtr overlapped);
}
