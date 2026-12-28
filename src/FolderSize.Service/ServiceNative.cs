// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderSize.Service;

/// <summary>Win32 declarations for the pipe and for access tokens (namedpipeapi.h, WinBase.h, winnt.h, securitybaseapi.h).</summary>
internal static partial class ServiceNative
{
    internal const uint PipeAccessDuplex = 0x3;
    internal const uint FileFlagFirstPipeInstance = 0x0008_0000;
    internal const uint FileFlagOverlapped = 0x4000_0000;
    internal const uint PipeRejectRemoteClients = 0x8; // Byte type, byte read mode and blocking are all 0.
    internal const uint PipeUnlimitedInstances = 255;
    internal const int ErrorAccessDenied = 5;

    internal const uint TokenQuery = 0x0008;
    internal const uint DriveFixed = 3;

    // TOKEN_INFORMATION_CLASS.
    internal const int TokenUser = 1;
    internal const int TokenGroups = 2;
    internal const int TokenImpersonationLevel = 9;
    internal const int TokenIntegrityLevel = 25;
    internal const int TokenIsAppContainer = 29;

    internal const uint GroupEnabled = 0x4;
    internal const uint GroupUseForDenyOnly = 0x10;
    internal const int SecurityImpersonation = 2;

    [StructLayout(LayoutKind.Sequential)]
    internal struct SecurityAttributes
    {
        public uint Length;
        public IntPtr SecurityDescriptor;
        public int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SidAndAttributes
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial SafePipeHandle CreateNamedPipe(
        string name, uint openMode, uint pipeMode, uint maxInstances, uint outBufferSize, uint inBufferSize, uint defaultTimeOut, in SecurityAttributes securityAttributes);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool ImpersonateNamedPipeClient(SafePipeHandle pipe);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool RevertToSelf();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);

    [LibraryImport("kernel32.dll")]
    internal static partial IntPtr GetCurrentThread();

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool OpenThreadToken(IntPtr thread, uint access, [MarshalAs(UnmanagedType.Bool)] bool openAsSelf, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass, void* information, uint length, out uint needed);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsTokenRestricted(SafeAccessTokenHandle token);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDriveTypeW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial uint GetDriveType(string root);

    internal const uint ThreadTerminate = 0x0001; // What CancelSynchronousIo asks for.

    [LibraryImport("kernel32.dll")]
    internal static partial uint GetCurrentThreadId();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial SafeWaitHandle OpenThread(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint threadId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CancelSynchronousIo(SafeWaitHandle thread);
}
