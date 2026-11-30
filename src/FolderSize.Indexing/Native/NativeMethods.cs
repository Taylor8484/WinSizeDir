// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderSize.Indexing.Native;

/// <summary>
/// Win32 declarations, written by hand from the Windows SDK 10.0.26100.0 headers
/// (fileapi.h, WinBase.h, minwinbase.h, winnt.h, securitybaseapi.h). Only documented,
/// read-only file and token functions are declared here.
/// </summary>
internal static partial class NativeMethods
{
    internal const uint FileListDirectory = 0x0001;
    internal const uint FileReadAttributes = 0x0080;
    internal const uint Synchronize = 0x0010_0000;

    internal const uint FileShareRead = 0x1;
    internal const uint FileShareWrite = 0x2;
    internal const uint FileShareDelete = 0x4;
    internal const uint FileShareAll = FileShareRead | FileShareWrite | FileShareDelete;

    internal const uint OpenExisting = 3;

    internal const uint FileFlagBackupSemantics = 0x0200_0000;
    internal const uint FileFlagOpenReparsePoint = 0x0020_0000;

    internal const int ErrorNoMoreFiles = 18;
    internal const int ErrorNotAllAssigned = 1300;

    // FILE_INFO_BY_HANDLE_CLASS (minwinbase.h).
    internal const int FileStandardInfo = 1;
    internal const int FileIdInfo = 18;
    internal const int FileIdExtdDirectoryInfo = 19;

    // FILE_ID_TYPE (WinBase.h).
    internal const int ExtendedFileIdType = 2;

    internal const uint TokenAdjustPrivileges = 0x0020;
    internal const uint TokenQuery = 0x0008;
    internal const uint SePrivilegeEnabled = 0x0000_0002;

    /// <summary><c>FILE_ID_DESCRIPTOR</c>: dwSize, Type, then a union aligned to 8 bytes.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    internal struct FileIdDescriptor
    {
        [FieldOffset(0)]
        public uint Size;

        [FieldOffset(4)]
        public int Type;

        [FieldOffset(8)]
        public ulong ExtendedIdLow;

        [FieldOffset(16)]
        public ulong ExtendedIdHigh;
    }

    /// <summary><c>FILE_ID_INFO</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct FileIdInfoData
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    /// <summary><c>FILE_STANDARD_INFO</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct FileStandardInfoData
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    /// <summary><c>LUID_AND_ATTRIBUTES</c> inside a one-element <c>TOKEN_PRIVILEGES</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct TokenPrivilegesOne
    {
        public uint PrivilegeCount;
        public uint LuidLow;
        public int LuidHigh;
        public uint Attributes;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial SafeFileHandle OpenFileById(
        SafeFileHandle volumeHint, in FileIdDescriptor fileId, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint flagsAndAttributes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool GetFileInformationByHandleEx(
        SafeFileHandle file, int fileInformationClass, void* buffer, uint bufferSize);

    // FSCTL_QUERY_FILE_LAYOUT = CTL_CODE(FILE_DEVICE_FILE_SYSTEM (9), 157, METHOD_NEITHER (3), FILE_ANY_ACCESS (0)) (winioctl.h).
    internal const uint FsctlQueryFileLayout = (9u << 16) | (157u << 2) | 3u;
    internal const uint QueryFileLayoutRestart = 0x1;
    internal const uint QueryFileLayoutIncludeNames = 0x2;
    internal const uint QueryFileLayoutIncludeStreams = 0x4;
    internal const uint QueryFileLayoutIncludeExtraInfo = 0x10;
    internal const uint QueryFileLayoutIncludeStreamsWithNoClustersAllocated = 0x20;
    internal const uint FileReadData = 0x0001;
    internal const int ErrorInsufficientBuffer = 122;
    internal const int FileAttributeTagInfo = 9;

    /// <summary><c>FILE_ATTRIBUTE_TAG_INFO</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct FileAttributeTagInfoData
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool DeviceIoControl(
        SafeFileHandle device, uint ioControlCode, void* inBuffer, uint inBufferSize, void* outBuffer, uint outBufferSize,
        out uint bytesReturned, IntPtr overlapped);

    // USN journal (winioctl.h): FSCTL_QUERY_USN_JOURNAL = CTL_CODE(9, 61, METHOD_BUFFERED, FILE_ANY_ACCESS),
    // FSCTL_READ_USN_JOURNAL = CTL_CODE(9, 46, METHOD_NEITHER, FILE_ANY_ACCESS). Only these two
    // journal control codes are declared: the indexer never creates, resizes or deletes a journal.
    internal const uint FsctlQueryUsnJournal = (9u << 16) | (61u << 2) | 0u;
    internal const uint FsctlReadUsnJournal = (9u << 16) | (46u << 2) | 3u;
    internal const int ErrorJournalDeleteInProgress = 1178;
    internal const int ErrorJournalNotActive = 1179;
    internal const int ErrorJournalEntryDeleted = 1181;
    internal const int ErrorOperationAborted = 995;
    internal const uint ThreadTerminate = 0x0001;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial IntPtr OpenThread(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint threadId);

    [LibraryImport("kernel32.dll")]
    internal static partial uint GetCurrentThreadId();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CancelSynchronousIo(IntPtr thread);

    internal const int ErrorMoreData = 234;
    internal const int ErrorHandleEof = 38;
    internal const uint FileNameNormalized = 0x0;
    internal const uint VolumeNameNone = 0x4;

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    internal static unsafe partial uint GetFinalPathNameByHandle(SafeFileHandle file, char* path, uint pathChars, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstFileNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial IntPtr FindFirstFileName(string fileName, uint flags, ref uint stringLength, char* linkName);

    [LibraryImport("kernel32.dll", EntryPoint = "FindNextFileNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool FindNextFileName(IntPtr findStream, ref uint stringLength, char* linkName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool FindClose(IntPtr findFile);

    [LibraryImport("kernel32.dll")]
    internal static partial IntPtr GetCurrentProcess();

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out SafeAccessTokenHandleWrapper tokenHandle);

    [LibraryImport("advapi32.dll", EntryPoint = "LookupPrivilegeValueW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool LookupPrivilegeValue(string? systemName, string name, out long luid);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool AdjustTokenPrivileges(
        SafeAccessTokenHandleWrapper tokenHandle, [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
        in TokenPrivilegesOne newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

    /// <summary>Token handle closed with <c>CloseHandle</c>.</summary>
    internal sealed class SafeAccessTokenHandleWrapper : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeAccessTokenHandleWrapper()
            : base(ownsHandle: true)
        {
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CloseHandle(IntPtr handle);
}
