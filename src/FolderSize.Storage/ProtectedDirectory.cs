// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;

namespace FolderSize.Storage;

/// <summary>
/// A directory only SYSTEM and Administrators can use (SPEC §4, §10). The index names every
/// file on the volume, and a privileged process renames and deletes files in this directory,
/// so another user must be able neither to read it nor to prepare or redirect it.
/// </summary>
/// <remarks>
/// An existing directory is checked, never repaired: one that is not protected may already
/// hold files another user planted. Needs an elevated caller.
/// <para>
/// A service with a restricted service SID can write only what grants that SID (or a few general
/// ones) access, so its own SID can be admitted as well (ADR-003). No other SID can.
/// </para>
/// </remarks>
public static class ProtectedDirectory
{
    // Rights over a parent directory that allow replacing or re-permissioning what is below it.
    // The generic bits are what an entry may hold instead of the specific ones.
    private const FileSystemRights ReplaceRights =
        FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions
        | FileSystemRights.TakeOwnership | (FileSystemRights)GenericAll;

    private const int GenericAll = 0x1000_0000;

    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    // NT SERVICE\TrustedInstaller, which owns the system drive's root and Windows directories.
    private static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    /// <summary>
    /// Creates <paramref name="path"/> with a protected access control list, or checks it if it
    /// exists. Its parent must exist; create nested directories one level at a time.
    /// </summary>
    /// <param name="path">A full path on a local drive.</param>
    /// <param name="service">The SID of the one service that may use it too (<c>S-1-5-80-…</c>), or null.</param>
    /// <exception cref="SecurityException">The directory, something in it or a parent is not safe to use.</exception>
    public static void CreateOrVerify(string path, SecurityIdentifier? service = null)
    {
        DirectoryInfo directory = Local(path);
        CheckService(service);
        VerifyParents(directory, service);

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(Administrators);
        foreach (SecurityIdentifier sid in service is null ? [LocalSystem, Administrators] : new[] { LocalSystem, Administrators, service })
        {
            security.AddAccessRule(new FileSystemAccessRule(
                sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }

        // The list is applied as the directory is created, so there is no moment without it.
        // When the directory exists this does nothing; the check below decides.
        directory.Create(security);
        VerifySelfAndContents(directory, service);
    }

    /// <summary>Checks <paramref name="path"/>, everything directly in it, and its parents.</summary>
    /// <param name="path">A full path on a local drive.</param>
    /// <param name="service">The SID of the one service that may use it too (<c>S-1-5-80-…</c>), or null.</param>
    /// <exception cref="SecurityException">The directory, something in it or a parent is not safe to use.</exception>
    public static void Verify(string path, SecurityIdentifier? service = null)
    {
        DirectoryInfo directory = Local(path);
        CheckService(service);
        VerifyParents(directory, service);
        VerifySelfAndContents(directory, service);
    }

    private static DirectoryInfo Local(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!Path.IsPathFullyQualified(path) || full.Length <= 3 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\')
        {
            throw new ArgumentException("Give a full path below the root of a local drive.", nameof(path));
        }

        return new DirectoryInfo(full);
    }

    // Per-service SIDs only: S-1-5-80 and five hash parts. S-1-5-80-0 is every service.
    private static void CheckService(SecurityIdentifier? service)
    {
        if (service is not null && !(service.Value.StartsWith("S-1-5-80-", StringComparison.Ordinal) && service.Value.Split('-').Length == 9))
        {
            throw new ArgumentException("Not the SID of one service.", nameof(service));
        }
    }

    private static void VerifyParents(DirectoryInfo directory, SecurityIdentifier? service)
    {
        for (DirectoryInfo? d = directory.Parent; d is not null; d = d.Parent)
        {
            RejectReparsePoint(d);
            DirectorySecurity security = d.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            RejectOwner(d, security, allowTrustedInstaller: true);
            foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
            {
                // Inherit-only entries do not apply to the parent itself; what they pass on is
                // shut out of the protected directory, or checked one level down.
                if (rule.AccessControlType == AccessControlType.Allow
                    && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0
                    && (rule.FileSystemRights & ReplaceRights) != 0
                    && (SecurityIdentifier)rule.IdentityReference != service
                    && !IsTrusted((SecurityIdentifier)rule.IdentityReference, allowTrustedInstaller: true))
                {
                    throw new SecurityException($"'{d.FullName}' lets {rule.IdentityReference} replace what is in it.");
                }
            }
        }
    }

    private static void VerifySelfAndContents(DirectoryInfo directory, SecurityIdentifier? service)
    {
        directory.Refresh();
        RejectReparsePoint(directory);
        DirectorySecurity security = directory.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        if (!security.AreAccessRulesProtected)
        {
            throw new SecurityException($"'{directory.FullName}' inherits permissions from its parent.");
        }

        RejectOwner(directory, security, allowTrustedInstaller: false);
        RejectOtherUsers(directory, security, service);

        // The defaults would skip hidden and system entries.
        var everything = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        foreach (FileSystemInfo entry in directory.EnumerateFileSystemInfos("*", everything))
        {
            RejectReparsePoint(entry);
            FileSystemSecurity entrySecurity = entry is DirectoryInfo d
                ? d.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner)
                : ((FileInfo)entry).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            RejectOwner(entry, entrySecurity, allowTrustedInstaller: false);
            RejectOtherUsers(entry, entrySecurity, service);
        }
    }

    private static void RejectReparsePoint(FileSystemInfo entry)
    {
        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new SecurityException($"'{entry.FullName}' is a reparse point.");
        }
    }

    private static void RejectOwner(FileSystemInfo entry, FileSystemSecurity security, bool allowTrustedInstaller)
    {
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !IsTrusted(owner, allowTrustedInstaller))
        {
            throw new SecurityException($"'{entry.FullName}' is not owned by SYSTEM or Administrators.");
        }
    }

    private static void RejectOtherUsers(FileSystemInfo entry, FileSystemSecurity security, SecurityIdentifier? service)
    {
        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow
                && (SecurityIdentifier)rule.IdentityReference != service
                && !IsTrusted((SecurityIdentifier)rule.IdentityReference, allowTrustedInstaller: false))
            {
                throw new SecurityException($"'{entry.FullName}' gives access to {rule.IdentityReference}.");
            }
        }
    }

    private static bool IsTrusted(SecurityIdentifier sid, bool allowTrustedInstaller) =>
        sid == LocalSystem || sid == Administrators || (allowTrustedInstaller && sid == TrustedInstaller);
}
