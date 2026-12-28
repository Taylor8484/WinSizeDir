// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using FolderSize.Tests.Shared;

namespace FolderSize.Service.Tests;

/// <summary>Who may see totals, which paths are accepted, and the per-user counting.</summary>
internal static class PolicyTests
{
    public static IEnumerable<(string, Action)> All()
    {
        yield return (nameof(SettingAndCallerDecide), SettingAndCallerDecide);
        yield return (nameof(OnlyPlainLocalPathsAreAccepted), OnlyPlainLocalPathsAreAccepted);
        yield return (nameof(QuotaIsPerKey), QuotaIsPerKey);
        yield return (nameof(SpaceLimitIsOneGigabyteOrFivePercent), SpaceLimitIsOneGigabyteOrFivePercent);
        yield return (nameof(ServiceSidMatchesWindows), ServiceSidMatchesWindows);
    }

    private static void SettingAndCallerDecide()
    {
        var user = new Caller("S-1-5-21-1", IsAdministrator: false, IsElevated: false, IsInteractive: true, IsSandboxed: false, CanImpersonate: true);
        Caller administrator = user with { IsAdministrator = true };
        Caller background = user with { IsInteractive = false };
        Caller elevated = administrator with { IsElevated = true };
        Check.True(elevated.MayAdminister && (elevated with { IsInteractive = false }).MayAdminister && !administrator.MayAdminister && !user.MayAdminister);
        Check.True(!(elevated with { IsSandboxed = true }).MayAdminister && !(elevated with { CanImpersonate = false }).MayAdminister);
        foreach (bool on in new[] { false, true })
        {
            Check.Equal(on, user.MaySeeTotals(on));
            Check.True(administrator.MaySeeTotals(on));
            Check.True(!background.MaySeeTotals(on));
            Check.True(user.MaySeeStatus && administrator.MaySeeStatus && !background.MaySeeStatus && !(administrator with { IsSandboxed = true }).MaySeeStatus);
            foreach (Caller caller in new[] { user, administrator })
            {
                Check.True(!(caller with { IsSandboxed = true }).MaySeeTotals(on));
                Check.True(!(caller with { CanImpersonate = false }).MaySeeTotals(on));
            }
        }
    }

    private static void OnlyPlainLocalPathsAreAccepted()
    {
        Check.Equal(@"\\?\C:\", Folders.Accept(@"C:\"));
        Check.Equal(@"\\?\c:\Users\a b", Folders.Accept(@"c:\Users\a b\"));
        Check.Equal(@"\\?\C:\x.\ y ", Folders.Accept(@"C:\x.\ y ")); // Opened literally, not tidied.
        foreach (string path in new[]
        {
            string.Empty, "C:", "C:x", "x", @"\", @"\x", @"\\server\share", @"\\?\C:\x", @"\\.\C:\", @"\??\C:\x", "C:/x", @"C:\a/b", @"C:\a\..\b", @"C:\.", @"C:\a\\b",
            @"C:\\", @"C:\a:stream", @"C:\a\:$I30:$INDEX_ALLOCATION", @"C:\*", @"C:\a?", "C:\\a\0b", "C:\\a\nb", @"é:\x", @"C:\" + new string('x', 256),
        })
        {
            Check.Equal(null, Folders.Accept(path), path);
        }
    }

    private static void SpaceLimitIsOneGigabyteOrFivePercent()
    {
        const long GB = 1L << 30;
        Check.Equal(GB, new DiskSpace(0, 1000 * GB).Kept);
        Check.Equal(GB, new DiskSpace(0, 20 * GB).Kept);
        Check.Equal(GB / 2, new DiskSpace(0, 10 * GB).Kept);
        Check.True(new DiskSpace(GB - 1, 1000 * GB) is { IsLow: true, HasRoom: false });
        Check.True(new DiskSpace(GB, 1000 * GB) is { IsLow: false, HasRoom: false }); // Goes on, but would not resume.
        Check.True(new DiskSpace(GB + (GB / 10), 1000 * GB) is { IsLow: false, HasRoom: true });
    }

    private static void QuotaIsPerKey()
    {
        var quota = new PipeServer.Quota();
        Check.True(quota.TryTake("a", 2) && quota.TryTake("a", 2) && !quota.TryTake("a", 2));
        Check.True(quota.TryTake("b", 2));
        quota.Release("a");
        Check.True(quota.TryTake("a", 2) && !quota.TryTake("a", 2));
    }

    // The SID Windows documents for TrustedInstaller.
    private static void ServiceSidMatchesWindows() =>
        Check.Equal("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", ServiceIdentity.SidOf("trustedinstaller").Value);
}
