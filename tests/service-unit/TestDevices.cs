// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderSize.Service.Tests;

/// <summary>
/// Holds a folder so that others who open it wait: no sharing, and an opportunistic lock whose
/// break is never acknowledged. Any program may do this to a folder it can open.
/// </summary>
internal sealed unsafe partial class HeldFolder : IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly byte* _memory; // The overlapped structure, then input and output of the request still pending.

    public HeldFolder(string path)
    {
        const uint backupSemanticsOverlapped = 0x0200_0000 | 0x4000_0000;
        const uint requestOplock = 0x0009_0240;
        const int ioPending = 997;
        const int bufferAt = 32;
        const int outputAt = 48;
        _handle = CreateFile(path, 0x0001 /* FILE_LIST_DIRECTORY */, 0, 0, 3 /* OPEN_EXISTING */, backupSemanticsOverlapped, 0);
        if (_handle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        _memory = (byte*)NativeMemory.AllocZeroed(128);
        *(ushort*)(_memory + bufferAt) = 1; // Version
        *(ushort*)(_memory + bufferAt + 2) = 12; // Size
        *(uint*)(_memory + bufferAt + 4) = 0x1 | 0x2; // Cache reads and the open handle.
        *(uint*)(_memory + bufferAt + 8) = 1; // A new request
        if (DeviceIoControl(_handle, requestOplock, _memory + bufferAt, 12, _memory + outputAt, 24, null, _memory)
            || Marshal.GetLastPInvokeError() != ioPending)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "The folder could not be held.");
        }
    }

    public void Dispose()
    {
        _handle.Dispose(); // Ends the request, but maybe not at once, so its memory is not freed.
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle device, uint code, void* input, uint inputSize, void* output, uint outputSize, uint* returned, void* overlapped);
}

/// <summary>A small NTFS drive with the test label, deleted when disposed.</summary>
internal sealed class VirtualDisk : IDisposable
{
    private readonly string _file = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "foldersize-test-" + Guid.NewGuid().ToString("N") + ".vhdx");

    private readonly char _letter;

    public VirtualDisk(char letter, int megabytes)
    {
        _letter = letter;
        if (Directory.Exists(Root))
        {
            throw new IOException($"Drive {letter}: is in use.");
        }

        DiskPart(
            $"create vdisk file=\"{_file}\" maximum={megabytes} type=expandable", $"select vdisk file=\"{_file}\"", "attach vdisk", "create partition primary",
            $"format fs=ntfs label={VolumeIndexer.TestVolumeLabel} quick", $"assign letter={letter}");
    }

    public string Root => _letter + @":\";

    public void CreateJournal() => ServiceProgramTests.Must("fsutil.exe", "usn", "createjournal", _letter + ":", "m=4194304", "a=1048576");

    public void Dispose()
    {
        DiskPart($"select vdisk file=\"{_file}\"", "detach vdisk");
        File.Delete(_file);
    }

    private void DiskPart(params string[] lines)
    {
        string script = _file + ".txt";
        File.WriteAllLines(script, lines);
        try
        {
            ServiceProgramTests.Must("diskpart.exe", "/s", script);
        }
        finally
        {
            File.Delete(script);
        }
    }
}
