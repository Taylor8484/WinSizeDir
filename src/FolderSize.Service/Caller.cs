// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FolderSize.Service;

/// <summary>What the policy needs to know about the user behind a request, all of it from Windows.</summary>
/// <param name="UserSid">The user's SID.</param>
/// <param name="IsAdministrator">A member of Administrators, elevated or not.</param>
/// <param name="IsElevated">A member of Administrators whose program runs with those rights.</param>
/// <param name="IsInteractive">Signed in to a desktop, Remote Desktop included.</param>
/// <param name="IsSandboxed">An app container, a restricted token or an integrity level below medium.</param>
/// <param name="CanImpersonate">The caller lets the service open folders as them.</param>
public sealed record Caller(string UserSid, bool IsAdministrator, bool IsElevated, bool IsInteractive, bool IsSandboxed, bool CanImpersonate)
{
    /// <summary>
    /// Whether this caller gets folder totals (threat model, decisions 1 and 4). The folder check
    /// of ADR-008 comes on top of this, for administrators too.
    /// </summary>
    /// <param name="showToEveryone">The administrator's setting, off by default.</param>
    /// <returns>True when totals may be given.</returns>
    public bool MaySeeTotals(bool showToEveryone) =>
        CanImpersonate && !IsSandboxed && (IsAdministrator || (showToEveryone && IsInteractive));

    /// <summary>
    /// Whether this caller may ask how the service is doing (threat model, P13). The setting does
    /// not matter: without this, nobody could tell "turned off" from "broken".
    /// </summary>
    public bool MaySeeStatus => !IsSandboxed && (IsAdministrator || IsInteractive);

    /// <summary>
    /// Whether this caller may give the service commands (threat model, P12). Unlike seeing
    /// sizes, that takes a program started as administrator.
    /// </summary>
    public bool MayAdminister => CanImpersonate && !IsSandboxed && IsElevated;

    /// <summary>Describes the user the current thread is acting as.</summary>
    /// <returns>The caller.</returns>
    /// <exception cref="Win32Exception">The thread is not impersonating anyone, or the token cannot be read.</exception>
    internal static unsafe Caller OfCurrentThread()
    {
        // Opened as the service: the user may not be allowed to open their own token this way.
        if (!ServiceNative.OpenThreadToken(ServiceNative.GetCurrentThread(), ServiceNative.TokenQuery, openAsSelf: true, out SafeAccessTokenHandle token))
        {
            int error = Marshal.GetLastPInvokeError();
            token.Dispose();
            throw new Win32Exception(error);
        }

        using (token)
        {
            string user;
            fixed (byte* p = Query(token, ServiceNative.TokenUser))
            {
                user = new SecurityIdentifier(((ServiceNative.SidAndAttributes*)p)->Sid).Value;
            }

            bool administrator = false;
            bool elevated = false;
            bool interactive = false;
            fixed (byte* p = Query(token, ServiceNative.TokenGroups))
            {
                uint count = *(uint*)p;
                var groups = (ServiceNative.SidAndAttributes*)(p + IntPtr.Size); // The array is aligned to a pointer.
                for (uint i = 0; i < count; i++)
                {
                    var sid = new SecurityIdentifier(groups[i].Sid);
                    uint attributes = groups[i].Attributes;

                    // An administrator's programs normally run with the group marked deny-only.
                    if (sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid))
                    {
                        administrator |= (attributes & (ServiceNative.GroupEnabled | ServiceNative.GroupUseForDenyOnly)) != 0;
                        elevated |= (attributes & (ServiceNative.GroupEnabled | ServiceNative.GroupUseForDenyOnly)) == ServiceNative.GroupEnabled;
                    }

                    interactive |= (attributes & ServiceNative.GroupEnabled) != 0 && sid.IsWellKnown(WellKnownSidType.InteractiveSid);
                }
            }

            uint integrity;
            fixed (byte* p = Query(token, ServiceNative.TokenIntegrityLevel))
            {
                // S-1-16-<level>
                string label = new SecurityIdentifier(((ServiceNative.SidAndAttributes*)p)->Sid).Value;
                integrity = uint.Parse(label.AsSpan(label.LastIndexOf('-') + 1), CultureInfo.InvariantCulture);
            }

            const uint medium = 0x2000;
            bool sandboxed = integrity < medium
                || ServiceNative.IsTokenRestricted(token)
                || BitConverter.ToUInt32(Query(token, ServiceNative.TokenIsAppContainer)) != 0;
            bool canImpersonate = BitConverter.ToInt32(Query(token, ServiceNative.TokenImpersonationLevel)) >= ServiceNative.SecurityImpersonation;
            return new Caller(user, administrator, elevated, interactive, sandboxed, canImpersonate);
        }
    }

    // The buffer is allocated pinned: the SIDs in it are found through pointers into itself.
    private static unsafe byte[] Query(SafeAccessTokenHandle token, int informationClass)
    {
        byte[] buffer = GC.AllocateArray<byte>(1024, pinned: true);
        while (true)
        {
            uint needed;
            fixed (byte* p = buffer)
            {
                if (ServiceNative.GetTokenInformation(token, informationClass, p, (uint)buffer.Length, out needed))
                {
                    return buffer;
                }
            }

            int error = Marshal.GetLastPInvokeError();
            if (error != 122 /* ERROR_INSUFFICIENT_BUFFER */ || needed <= buffer.Length)
            {
                throw new Win32Exception(error);
            }

            buffer = GC.AllocateArray<byte>((int)needed, pinned: true);
        }
    }
}

/// <summary>Names the service to Windows.</summary>
public static class ServiceIdentity
{
    /// <summary>The SID Windows gives the service called <paramref name="serviceName"/>, whether or not it exists.</summary>
    /// <param name="serviceName">The service's short name.</param>
    /// <returns>The SID, <c>S-1-5-80-…</c>.</returns>
    public static SecurityIdentifier SidOf(string serviceName)
    {
        ArgumentException.ThrowIfNullOrEmpty(serviceName);
#pragma warning disable CA5350 // Windows defines the SID as the SHA-1 of the name; nothing relies on its strength here.
        byte[] hash = SHA1.HashData(Encoding.Unicode.GetBytes(serviceName.ToUpperInvariant()));
#pragma warning restore CA5350
        var sid = new StringBuilder("S-1-5-80");
        for (int i = 0; i < hash.Length; i += 4)
        {
            sid.Append(CultureInfo.InvariantCulture, $"-{BinaryPrimitives.ReadUInt32LittleEndian(hash.AsSpan(i))}");
        }

        return new SecurityIdentifier(sid.ToString());
    }
}
