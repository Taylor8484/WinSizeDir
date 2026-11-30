// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using FolderSize.Indexing.Native;
using Microsoft.Win32.SafeHandles;

namespace FolderSize.Indexing;

/// <summary>Current state of one file, read by identity.</summary>
/// <param name="EndOfFile">Logical size from the file record (<c>FileStandardInfo</c>).</param>
/// <param name="AllocationSize">Allocated size from the file record.</param>
/// <param name="NumberOfLinks">Hard-link count from the file record.</param>
/// <param name="IsDirectory">True for a directory.</param>
/// <param name="DeletePending">True when the file is being deleted.</param>
public readonly record struct FileState(long EndOfFile, long AllocationSize, uint NumberOfLinks, bool IsDirectory, bool DeletePending);

/// <summary>
/// Reads the current state of a file by its identifier, without opening its data: the
/// prototype of the re-query side of SPEC §5.3 (<c>IFileStateReader</c>). Handles are opened
/// with <c>FILE_READ_ATTRIBUTES</c> only, backup semantics and full sharing.
/// </summary>
public sealed class FileStateReader : IDisposable
{
    private const uint AttributeAccess = NativeMethods.FileReadAttributes | NativeMethods.Synchronize;

    private readonly SafeFileHandle _volumeHint;

    /// <summary>Opens a volume hint handle on the directory <paramref name="anyDirectoryOnVolume"/>.</summary>
    /// <param name="anyDirectoryOnVolume">Any directory on the volume to read from.</param>
    public FileStateReader(string anyDirectoryOnVolume)
    {
        _volumeHint = NativeMethods.CreateFile(
            anyDirectoryOnVolume, NativeMethods.FileListDirectory | AttributeAccess, NativeMethods.FileShareAll, 0,
            NativeMethods.OpenExisting, NativeMethods.FileFlagBackupSemantics | NativeMethods.FileFlagOpenReparsePoint, 0);
        if (_volumeHint.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            _volumeHint.Dispose();
            throw new System.ComponentModel.Win32Exception(error, $"Cannot open '{anyDirectoryOnVolume}'.");
        }
    }

    /// <summary>The identity of the file or directory at <paramref name="path"/>, without opening its data.</summary>
    /// <param name="path">A full path.</param>
    /// <param name="id">The identity on success.</param>
    /// <param name="win32Error">The error on failure.</param>
    /// <returns>True on success.</returns>
    public static bool TryGetId(string path, out FileId128 id, out int win32Error)
    {
        id = default;
        using SafeFileHandle handle = NativeMethods.CreateFile(
            path, AttributeAccess, NativeMethods.FileShareAll, 0, NativeMethods.OpenExisting,
            NativeMethods.FileFlagBackupSemantics | NativeMethods.FileFlagOpenReparsePoint, 0);
        if (handle.IsInvalid)
        {
            win32Error = Marshal.GetLastPInvokeError();
            return false;
        }

        (id, _) = DirectoryProvider.QueryId(handle);
        win32Error = 0;
        return true;
    }

    /// <summary>Reads the current size and link count of <paramref name="id"/>.</summary>
    /// <param name="id">The file identifier.</param>
    /// <param name="state">The state when the call succeeds.</param>
    /// <param name="win32Error">The error when it fails; a deleted file fails to open.</param>
    /// <returns>True on success.</returns>
    public unsafe bool TryRead(FileId128 id, out FileState state, out int win32Error)
    {
        state = default;
        using SafeFileHandle handle = DirectoryProvider.OpenById(_volumeHint, id, AttributeAccess);
        if (handle.IsInvalid)
        {
            win32Error = Marshal.GetLastPInvokeError();
            return false;
        }

        NativeMethods.FileStandardInfoData info;
        if (!NativeMethods.GetFileInformationByHandleEx(handle, NativeMethods.FileStandardInfo, &info, (uint)sizeof(NativeMethods.FileStandardInfoData)))
        {
            win32Error = Marshal.GetLastPInvokeError();
            return false;
        }

        win32Error = 0;
        state = new FileState(info.EndOfFile, info.AllocationSize, info.NumberOfLinks, info.Directory != 0, info.DeletePending != 0);
        return true;
    }

    /// <summary>Returns one current path of <paramref name="id"/>, without the volume name (for example <c>\fx\a.bin</c>).</summary>
    /// <param name="id">The file identifier.</param>
    /// <param name="path">The path on success.</param>
    /// <param name="win32Error">The error on failure.</param>
    /// <returns>True on success.</returns>
    public unsafe bool TryGetPath(FileId128 id, out string path, out int win32Error)
    {
        path = string.Empty;
        using SafeFileHandle handle = DirectoryProvider.OpenById(_volumeHint, id, AttributeAccess);
        if (handle.IsInvalid)
        {
            win32Error = Marshal.GetLastPInvokeError();
            return false;
        }

        char[] buffer = new char[1024];
        while (true)
        {
            uint written;
            fixed (char* p = buffer)
            {
                written = NativeMethods.GetFinalPathNameByHandle(handle, p, (uint)buffer.Length, NativeMethods.FileNameNormalized | NativeMethods.VolumeNameNone);
            }

            if (written == 0)
            {
                win32Error = Marshal.GetLastPInvokeError();
                return false;
            }

            if (written < buffer.Length)
            {
                path = new string(buffer, 0, (int)written);
                win32Error = 0;
                return true;
            }

            // The return value is the required size, terminator included.
            if (written > 32768)
            {
                win32Error = NativeMethods.ErrorMoreData;
                return false;
            }

            buffer = new char[written];
        }
    }

    /// <summary>
    /// Lists every hard-link name of the file at <paramref name="path"/> with
    /// <c>FindFirstFileNameW</c>/<c>FindNextFileNameW</c>. Names are returned without the
    /// volume name, as the API returns them.
    /// </summary>
    /// <param name="path">A full path to the file, with its drive letter.</param>
    /// <param name="names">Receives the names in API order.</param>
    /// <param name="win32Error">The error when enumeration stopped early, otherwise 0.</param>
    /// <returns>True when every name was listed.</returns>
    public static unsafe bool TryGetLinkNames(string path, List<string> names, out int win32Error)
    {
        ArgumentNullException.ThrowIfNull(names);

        // Room for the longest NTFS path, so ERROR_MORE_DATA cannot occur.
        char[] buffer = new char[32768];
        uint length = (uint)buffer.Length;
        IntPtr find;
        fixed (char* p = buffer)
        {
            find = NativeMethods.FindFirstFileName(path, 0, ref length, p);
        }

        if (find == -1)
        {
            win32Error = Marshal.GetLastPInvokeError();
            return false;
        }

        try
        {
            names.Add(TerminatedString(buffer, length));
            while (true)
            {
                length = (uint)buffer.Length;
                bool ok;
                fixed (char* p = buffer)
                {
                    ok = NativeMethods.FindNextFileName(find, ref length, p);
                }

                if (!ok)
                {
                    int error = Marshal.GetLastPInvokeError();
                    win32Error = error == NativeMethods.ErrorHandleEof ? 0 : error;
                    return win32Error == 0;
                }

                names.Add(TerminatedString(buffer, length));
            }
        }
        finally
        {
            NativeMethods.FindClose(find);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _volumeHint.Dispose();

    // The string ends at its terminator; the reported length only bounds the search.
    private static string TerminatedString(char[] buffer, uint length)
    {
        int limit = (int)Math.Min(length, (uint)buffer.Length);
        ReadOnlySpan<char> span = buffer.AsSpan(0, limit);
        int end = span.IndexOf('\0');
        return new string(end >= 0 ? span[..end] : span);
    }
}
