// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FolderSize.Indexing.Native;

namespace FolderSize.Indexing;

/// <summary>Result of enabling a privilege on the current process token.</summary>
public enum PrivilegeResult
{
    /// <summary>The privilege is now enabled.</summary>
    Enabled,

    /// <summary>The token does not hold the privilege (for example, not elevated).</summary>
    NotHeld,

    /// <summary>A call failed; see the Win32 error.</summary>
    Failed,
}

/// <summary>Enables privileges on the current process token. Read-only use of the file system only.</summary>
public static class Privileges
{
    /// <summary><c>SeBackupPrivilege</c>: read any file or directory regardless of its ACL.</summary>
    public const string Backup = "SeBackupPrivilege";

    /// <summary>Enables <paramref name="privilegeName"/> on the current process token.</summary>
    /// <param name="privilegeName">The privilege constant name, such as <see cref="Backup"/>.</param>
    /// <param name="win32Error">The last Win32 error when the result is not <see cref="PrivilegeResult.Enabled"/>.</param>
    /// <returns>Whether the privilege is now enabled.</returns>
    public static PrivilegeResult Enable(string privilegeName, out int win32Error)
    {
        win32Error = 0;
        if (!NativeMethods.OpenProcessToken(
                NativeMethods.GetCurrentProcess(),
                NativeMethods.TokenAdjustPrivileges | NativeMethods.TokenQuery,
                out NativeMethods.SafeAccessTokenHandleWrapper token))
        {
            win32Error = Marshal.GetLastPInvokeError();
            token.Dispose();
            return PrivilegeResult.Failed;
        }

        using (token)
        {
            if (!NativeMethods.LookupPrivilegeValue(null, privilegeName, out long luid))
            {
                win32Error = Marshal.GetLastPInvokeError();
                return PrivilegeResult.Failed;
            }

            var state = new NativeMethods.TokenPrivilegesOne
            {
                PrivilegeCount = 1,
                LuidLow = unchecked((uint)luid),
                LuidHigh = unchecked((int)(luid >> 32)),
                Attributes = NativeMethods.SePrivilegeEnabled,
            };

            // AdjustTokenPrivileges succeeds even when the privilege is not held; the
            // last error then says ERROR_NOT_ALL_ASSIGNED.
            Marshal.SetLastPInvokeError(0);
            if (!NativeMethods.AdjustTokenPrivileges(token, false, state, 0, 0, 0))
            {
                win32Error = Marshal.GetLastPInvokeError();
                return PrivilegeResult.Failed;
            }

            win32Error = Marshal.GetLastPInvokeError();
            return win32Error == NativeMethods.ErrorNotAllAssigned ? PrivilegeResult.NotHeld : PrivilegeResult.Enabled;
        }
    }
}
