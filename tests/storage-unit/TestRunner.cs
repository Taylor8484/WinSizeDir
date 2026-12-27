// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using FolderSize.Tests.Shared;

namespace FolderSize.Storage.Tests;

/// <summary>
/// Runs the storage tests: <c>FolderSize.Storage.Tests [name filter] [--kills N]</c>. The
/// child modes used by the crash tests are internal.
/// </summary>
internal static class TestRunner
{
    public static int Main(string[] args)
    {
        if (args.Length == 3 && args[0].StartsWith("child-", StringComparison.Ordinal))
        {
            return CrashTests.Child(args[0], args[1], int.Parse(args[2], CultureInfo.InvariantCulture));
        }

        string? filter = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--kills" && i + 1 < args.Length)
            {
                CrashTests.Kills = int.Parse(args[++i], CultureInfo.InvariantCulture);
            }
            else
            {
                filter = args[i];
            }
        }

        var tests = new List<(string Name, Action Body)>();
        tests.AddRange(BasicTests.All());
        tests.AddRange(StoreTests.All());
        tests.AddRange(PendingTests.All());
        tests.AddRange(HugeSizeTests.All());
        tests.AddRange(BatchRequeryTests.All());
        tests.AddRange(ProtectedDirectoryTests.All());
        tests.AddRange(CrashTests.All());

        int passed = 0;
        int failed = 0;
        foreach ((string name, Action body) in tests)
        {
            if (filter is not null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                body();
                passed++;
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"[ PASS ] {name} ({clock.Elapsed.TotalSeconds:F1} s)"));
            }
            catch (CheckFailedException e)
            {
                failed++;
                Console.WriteLine($"[ FAIL ] {name}: {e.Message}");
            }
#pragma warning disable CA1031 // A test that throws anything else is a failure, reported and counted.
            catch (Exception e)
#pragma warning restore CA1031
            {
                failed++;
                Console.WriteLine($"[ FAIL ] {name}: unexpected {e.GetType().Name}: {e.Message}");
            }
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{passed} passed, {failed} failed"));
        return failed == 0 && passed > 0 ? 0 : 1;
    }
}
