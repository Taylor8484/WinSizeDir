// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using FolderSize.Indexing;
using FolderSize.Indexing.Native;
using FolderSize.Ipc;
using Microsoft.Win32.SafeHandles;

namespace FolderSize.Service;

/// <summary>Where the pipe server gets totals from. Called from several threads at once.</summary>
public interface IFolderTotals
{
    /// <summary>The total of a folder the caller has already been allowed to list.</summary>
    /// <param name="folder">The folder.</param>
    /// <returns>The answer; NotAvailable when the volume or folder is not indexed.</returns>
    FolderAnswer Find(FolderIdentity folder);

    /// <summary>The state of every volume there should be totals for, problems included.</summary>
    /// <returns>One report per volume.</returns>
    IReadOnlyList<VolumeReport> Report();

    /// <summary>Has a volume's index thrown away and built again. Only for callers already allowed to ask for it (P12).</summary>
    /// <param name="letter">The drive letter, in capitals.</param>
    /// <returns>False when the volume is not one there should be totals for.</returns>
    bool Rebuild(char letter);

    /// <summary>Told whenever a volume's sizes change, or it starts or stops giving them.</summary>
    DriveChanges Changes { get; }
}

/// <summary>A folder, by identity.</summary>
/// <param name="Volume">The GUID in the volume's name, <c>\\?\Volume{…}\</c>. Unlike a serial number it is not copied with a disk image.</param>
/// <param name="Id">The folder's file identifier.</param>
public readonly record struct FolderIdentity(Guid Volume, FileId128 Id);

/// <summary>Turns a path sent by a caller into the identity of a folder that caller may list.</summary>
internal static class Folders
{
    private const string VolumePrefix = @"\\?\Volume{";
    private static readonly SearchValues<char> NotInNames = SearchValues.Create(
        "/:*?\"<>|\0\u0001\u0002\u0003\u0004\u0005\u0006\u0007\u0008\u0009\u000A\u000B\u000C\u000D\u000E\u000F\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001A\u001B\u001C\u001D\u001E\u001F");

    private const uint OpenedName = 0x8;
    private const uint VolumeNameGuid = 0x1;

    /// <summary>
    /// The path to open, or null when the request is not a plain full path on a drive letter: no
    /// network, device or relative path, no alternate stream. The <c>\\?\</c> form makes Windows
    /// open exactly the text checked here.
    /// </summary>
    /// <param name="path">The path as sent.</param>
    /// <returns>The path to open or null.</returns>
    internal static string? Accept(string path)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
        {
            return null;
        }

        ReadOnlySpan<char> rest = path.AsSpan(3);
        if (rest.Length > 1 && rest.EndsWith("\\"))
        {
            rest = rest[..^1];
        }

        if (!rest.IsEmpty)
        {
            foreach (Range range in rest.Split('\\'))
            {
                ReadOnlySpan<char> name = rest[range];
                if (name.Length is 0 or > 255 || name is "." or ".." || name.ContainsAny(NotInNames))
                {
                    return null;
                }
            }
        }

        return string.Concat(@"\\?\", path.AsSpan(0, 3), rest);
    }

    /// <summary>
    /// Opens a folder for listing. Call it while impersonating: Windows then checks the caller's
    /// rights, and finds the drive letter in the caller's own session. The handle is what every
    /// later step uses, so the path is never looked up twice.
    /// </summary>
    /// <param name="accepted">A path from <see cref="Accept"/>.</param>
    /// <returns>The handle, or null for any failure.</returns>
    internal static SafeFileHandle? Open(string accepted)
    {
        // Asked first because opening a network drive could be slow.
        if (ServiceNative.GetDriveType(accepted[4..7]) != ServiceNative.DriveFixed)
        {
            return null;
        }

        SafeFileHandle handle = NativeMethods.CreateFile(
            accepted, NativeMethods.FileListDirectory | NativeMethods.FileReadAttributes | NativeMethods.Synchronize,
            NativeMethods.FileShareAll, 0, NativeMethods.OpenExisting,
            NativeMethods.FileFlagBackupSemantics | NativeMethods.FileFlagOpenReparsePoint, 0);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        return handle;
    }

    /// <summary>Identifies an opened folder.</summary>
    /// <param name="handle">A handle from <see cref="Open"/>.</param>
    /// <returns>The identity, or null for a file, a junction or other reparse point, or something not on a local volume.</returns>
    internal static unsafe FolderIdentity? Identify(SafeFileHandle handle)
    {
        const uint directory = 0x10;
        const uint reparsePoint = 0x400;
        NativeMethods.FileAttributeTagInfoData tag;
        if (!NativeMethods.GetFileInformationByHandleEx(handle, NativeMethods.FileAttributeTagInfo, &tag, (uint)sizeof(NativeMethods.FileAttributeTagInfoData))
            || (tag.FileAttributes & (directory | reparsePoint)) != directory)
        {
            return null;
        }

        try
        {
            return VolumeOf(handle) is Guid volume ? new FolderIdentity(volume, DirectoryProvider.QueryId(handle).Id) : null;
        }
        catch (Win32Exception)
        {
            return null; // For example a file system without 128-bit identifiers.
        }
    }

    private static unsafe Guid? VolumeOf(SafeFileHandle handle)
    {
        char[] buffer = ArrayPool<char>.Shared.Rent(33_000);
        try
        {
            uint length;
            fixed (char* p = buffer)
            {
                length = NativeMethods.GetFinalPathNameByHandle(handle, p, (uint)buffer.Length, OpenedName | VolumeNameGuid);
            }

            const int guidLength = 36;
            return length > VolumePrefix.Length + guidLength && length < buffer.Length
                && buffer.AsSpan().StartsWith(VolumePrefix, StringComparison.OrdinalIgnoreCase)
                && Guid.TryParseExact(buffer.AsSpan(VolumePrefix.Length, guidLength), "D", out Guid volume)
                ? volume
                : null;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }
}
