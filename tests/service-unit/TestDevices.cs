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
    internal static partial SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool DeviceIoControl(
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

    /// <summary>All bytes written to the drive since some moment, the file system's own included.</summary>
    public unsafe long BytesWritten()
    {
        const uint diskPerformance = 0x0007_0020;
        const int size = 88;
        using SafeFileHandle volume = HeldFolder.CreateFile($@"\\.\{_letter}:", 0, 3, 0, 3 /* OPEN_EXISTING */, 0, 0);
        long* counters = stackalloc long[size / sizeof(long)];
        uint returned;
        return !volume.IsInvalid && HeldFolder.DeviceIoControl(volume, diskPerformance, null, 0, counters, size, &returned, null)
            ? counters[1]
            : throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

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

/// <summary>The token of a program in an app container, the sandbox of Store apps and browsers.</summary>
internal sealed unsafe partial class AppContainer : IDisposable
{
    private const string Name = "FolderSize.Test";

    public AppContainer()
    {
        Marshal.ThrowExceptionForHR(CreateAppContainerProfile(Name, Name, Name, null, 0, out IntPtr sid));
        try
        {
            Token = TokenOfProgramIn(sid);
        }
        catch
        {
            _ = DeleteAppContainerProfile(Name);
            throw;
        }
        finally
        {
            _ = FreeSid(sid);
        }
    }

    public SafeAccessTokenHandle Token { get; }

    public void Dispose()
    {
        Token.Dispose();
        _ = DeleteAppContainerProfile(Name);
    }

    // Starts a program there without letting it run, copies its token and ends it.
    private static SafeAccessTokenHandle TokenOfProgramIn(IntPtr container)
    {
        const nuint securityCapabilities = 0x20009;
        const uint suspendedExtended = 0x4 | 0x0008_0000;
        const uint queryDuplicateImpersonate = 0x8 | 0x2 | 0x4;
        const int impersonationLevel = 2;
        const int impersonationToken = 2;
        nuint size = 0;
        _ = InitializeProcThreadAttributeList(null, 1, 0, ref size);
        void* attributes = NativeMemory.AllocZeroed(size);
        try
        {
            // SECURITY_CAPABILITIES: the container, then no capabilities.
            IntPtr* capabilities = stackalloc IntPtr[3];
            capabilities[0] = container;
            capabilities[1] = 0;
            capabilities[2] = 0;
            Check(InitializeProcThreadAttributeList(attributes, 1, 0, ref size));
            Check(UpdateProcThreadAttribute(attributes, 0, securityCapabilities, capabilities, (nuint)(3 * sizeof(IntPtr)), null, null));

            // STARTUPINFOEXW: its size first, the attribute list last.
            const int startupSize = 112;
            byte* startup = stackalloc byte[startupSize];
            new Span<byte>(startup, startupSize).Clear();
            *(int*)startup = startupSize;
            *(void**)(startup + 104) = attributes;
            IntPtr* process = stackalloc IntPtr[3]; // The process, its thread, and their numbers.
            Check(CreateProcess(Path.Combine(Environment.SystemDirectory, "cmd.exe"), null, null, null, false, suspendedExtended, null, null, startup, process));
            try
            {
                Check(OpenProcessToken(process[0], queryDuplicateImpersonate, out SafeAccessTokenHandle primary));
                using (primary)
                {
                    Check(DuplicateTokenEx(primary, queryDuplicateImpersonate, null, impersonationLevel, impersonationToken, out SafeAccessTokenHandle token));
                    return token;
                }
            }
            finally
            {
                _ = TerminateProcess(process[0], 0);
                _ = CloseHandle(process[1]);
                _ = CloseHandle(process[0]);
            }
        }
        finally
        {
            NativeMemory.Free(attributes);
        }

        static void Check(bool success)
        {
            if (!success)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
    }

    [LibraryImport("userenv.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateAppContainerProfile(string name, string displayName, string description, void* capabilities, uint count, out IntPtr sid);

    [LibraryImport("userenv.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DeleteAppContainerProfile(string name);

    [LibraryImport("advapi32.dll")]
    private static partial IntPtr FreeSid(IntPtr sid);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(void* list, uint count, uint flags, ref nuint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(void* list, uint flags, nuint attribute, void* value, nuint size, void* previous, nuint* returned);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcess(
        string program, char* commandLine, void* processSecurity, void* threadSecurity, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint flags, void* environment, string? directory, void* startup, void* process);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(IntPtr process, uint code);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access, void* security, int level, int type, out SafeAccessTokenHandle copy);
}
