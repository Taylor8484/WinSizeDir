// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FolderSize.Service.Tests;

/// <summary>Runs the service tests: <c>FolderSize.Service.Tests [name filter] [--with-test-user] [--with-service PROGRAM]</c>.</summary>
internal static class TestRunner
{
    public static int Main(string[] args)
    {
        if (args is ["--flood", string pipe, string folder])
        {
            return SecondUserTests.Flood(pipe, folder); // Started by FloodFromAnotherSessionDoesNotStopOthers.
        }

        if (args is ["--measure-writes"])
        {
            return WriteMeasurement.Run(TimeSpan.FromSeconds(60)); // Not a test: it reports, on a throwaway machine.
        }

        bool withTestUser = args.Contains("--with-test-user");
        int at = Array.IndexOf(args, "--with-service");
        string? program = at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
        string? filter = args.FirstOrDefault(a => a != program && !a.StartsWith("--", StringComparison.Ordinal));

        var tests = new List<(string Name, Action Body)>();
        tests.AddRange(ProtocolTests.All());
        tests.AddRange(PolicyTests.All());
        tests.AddRange(PipeTests.All());
        tests.AddRange(ChangeTests.All(withTestUser));
        tests.AddRange(CliTests.All());
        tests.AddRange(SecondUserTests.All(withTestUser));
        tests.AddRange(IndexerTests.All(withTestUser));
        tests.AddRange(ServiceProgramTests.All(withTestUser ? program : null));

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
#pragma warning disable CA1031 // Any exception is a failure, reported and counted.
            catch (Exception e)
#pragma warning restore CA1031
            {
                failed++;
                Console.WriteLine($"[ FAIL ] {name}: {e.GetType().Name}: {e.Message}");
            }
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{passed} passed, {failed} failed"));
        return failed == 0 && passed > 0 ? 0 : 1;
    }
}
