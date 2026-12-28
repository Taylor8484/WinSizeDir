// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using FolderSize.Tests.Shared;

namespace FolderSize.Storage.Tests;

/// <summary>
/// The protected index directory. These need an elevated process, because only one can create
/// objects owned by Administrators; otherwise each prints a note and checks nothing. They work
/// in a new directory under %ProgramData%, the location the product is meant to use, since a
/// user's own temporary directory is rightly refused as a parent.
/// </summary>
internal static class ProtectedDirectoryTests
{
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    public static IEnumerable<(string, Action)> All()
    {
        yield return (nameof(CreatesAndReopens), Elevated(CreatesAndReopens));
        yield return (nameof(RefusesInheritedPermissions), Elevated(RefusesInheritedPermissions));
        yield return (nameof(RefusesAnotherOwner), Elevated(RefusesAnotherOwner));
        yield return (nameof(RefusesOpenedPermissions), Elevated(RefusesOpenedPermissions));
        yield return (nameof(RefusesReadableFileInside), Elevated(RefusesReadableFileInside));
        yield return (nameof(RefusesReparsePoints), Elevated(RefusesReparsePoints));
        yield return (nameof(RefusesReplaceableParent), Elevated(RefusesReplaceableParent));
        yield return (nameof(AdmitsOneServiceWhenAsked), Elevated(AdmitsOneServiceWhenAsked));
        yield return (nameof(RefusesPathsThatAreNotLocal), RefusesPathsThatAreNotLocal);
    }

    private static Action Elevated(Action<string> body) => () =>
    {
        if (!Environment.IsPrivilegedProcess)
        {
            Console.WriteLine("    note: NOT CHECKED, needs an elevated process");
            return;
        }

        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "foldersize-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            ProtectedDirectory.CreateOrVerify(root);
            body(root);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true); // Removes links, not their targets.
            }
        }
    };

    private static void Allow(string path, SecurityIdentifier sid, FileSystemRights rights)
    {
        var d = new DirectoryInfo(path);
        DirectorySecurity s = d.GetAccessControl();
        s.AddAccessRule(new FileSystemAccessRule(sid, rights, AccessControlType.Allow));
        d.SetAccessControl(s);
    }

    private static void CreatesAndReopens(string root)
    {
        string path = Path.Combine(root, "Indexes");
        IndexDirectory dir = IndexDirectory.OpenProtected(path, "vol");
        long g = Helpers.BuildAndPublish(dir, new Model(3));

        // The database, its pointer and any sidecar were created by this process and pass too.
        Check.Equal(g, IndexDirectory.OpenProtected(path, "vol").Current());
        ProtectedDirectory.Verify(root);
    }

    private static void RefusesInheritedPermissions(string root)
    {
        // Directly under %ProgramData%, as another user could create it before installation.
        string path = root + "-open";
        Directory.CreateDirectory(path);
        try
        {
            Check.Throws<SecurityException>(() => IndexDirectory.OpenProtected(path, "vol"));
        }
        finally
        {
            Directory.Delete(path);
        }
    }

    private static void RefusesAnotherOwner(string root)
    {
        using var me = WindowsIdentity.GetCurrent();
        string path = Path.Combine(root, "owned");
        ProtectedDirectory.CreateOrVerify(path);
        var d = new DirectoryInfo(path);
        DirectorySecurity s = d.GetAccessControl();
        s.SetOwner(me.User!);
        d.SetAccessControl(s);
        if (me.IsSystem)
        {
            Console.WriteLine("    note: NOT CHECKED, running as SYSTEM");
            return;
        }

        Check.Throws<SecurityException>(() => ProtectedDirectory.CreateOrVerify(path));
    }

    private static void RefusesOpenedPermissions(string root)
    {
        string path = Path.Combine(root, "opened");
        ProtectedDirectory.CreateOrVerify(path);
        Allow(path, Users, FileSystemRights.Read);
        Check.Throws<SecurityException>(() => ProtectedDirectory.CreateOrVerify(path));
    }

    private static void RefusesReadableFileInside(string root)
    {
        string path = Path.Combine(root, "vol.current");
        File.WriteAllText(path, "1");
        ProtectedDirectory.Verify(root);
        var f = new FileInfo(path);
        FileSecurity s = f.GetAccessControl();
        s.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.Read, AccessControlType.Allow));
        f.SetAccessControl(s);
        Check.Throws<SecurityException>(() => ProtectedDirectory.Verify(root));
    }

    private static void RefusesReparsePoints(string root)
    {
        string target = Path.Combine(root, "target");
        ProtectedDirectory.CreateOrVerify(target);
        string link = Path.Combine(root, "link");
        Directory.CreateSymbolicLink(link, target);
        Check.Throws<SecurityException>(() => ProtectedDirectory.CreateOrVerify(link)); // The directory itself.
        Check.Throws<SecurityException>(() => ProtectedDirectory.CreateOrVerify(Path.Combine(link, "below"))); // A parent.
        Check.Throws<SecurityException>(() => ProtectedDirectory.Verify(root)); // Something inside.
        Check.True(!Directory.Exists(Path.Combine(target, "below")));
    }

    private static void RefusesReplaceableParent(string root)
    {
        string parent = Path.Combine(root, "parent");
        ProtectedDirectory.CreateOrVerify(parent);
        Allow(parent, Users, FileSystemRights.Modify);
        Check.Throws<SecurityException>(() => ProtectedDirectory.CreateOrVerify(Path.Combine(parent, "child")));
        Check.True(!Directory.Exists(Path.Combine(parent, "child")));
    }

    private static void AdmitsOneServiceWhenAsked(string root)
    {
        var service = new SecurityIdentifier("S-1-5-80-1-2-3-4-5");
        string path = Path.Combine(root, "service");
        IndexDirectory dir = IndexDirectory.OpenProtected(path, "vol", service);
        Helpers.BuildAndPublish(dir, new Model(3));
        ProtectedDirectory.Verify(path, service);
        ProtectedDirectory.CreateOrVerify(Path.Combine(path, "below"), service); // As a parent.

        Check.Throws<SecurityException>(() => ProtectedDirectory.Verify(path)); // Not unless asked.
        Check.Throws<SecurityException>(() => ProtectedDirectory.Verify(path, new SecurityIdentifier("S-1-5-80-1-2-3-4-6")));
        foreach (string sid in new[] { "S-1-5-80-0", "S-1-5-32-545", "S-1-1-0" })
        {
            Check.Throws<ArgumentException>(() => ProtectedDirectory.CreateOrVerify(path, new SecurityIdentifier(sid)));
        }
    }

    private static void RefusesPathsThatAreNotLocal()
    {
        foreach (string path in new[] { "relative", @"C:\", @"\\server\share\x", @"\\?\C:\x", @"C:x" })
        {
            Check.Throws<ArgumentException>(() => ProtectedDirectory.CreateOrVerify(path));
        }
    }
}
