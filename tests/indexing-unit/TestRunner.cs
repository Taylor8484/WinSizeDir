// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;

using FolderSize.Tests.Shared;

namespace FolderSize.Indexing.Tests;

/// <summary>Runs every test, or those whose name contains the first argument.</summary>
internal static class TestRunner
{
    public static int Main(string[] args)
    {
        string? filter = args.Length > 0 ? args[0] : null;
        var tests = new List<(string Name, Action Body)>();
        tests.AddRange(ParserTests.All());
        tests.AddRange(AccountingTests.All());
        tests.AddRange(AggregationTests.All());
        tests.AddRange(FileLayoutParserTests.All());
        tests.AddRange(UsnRecordParserTests.All());

        int passed = 0;
        int failed = 0;
        foreach ((string name, Action body) in tests)
        {
            if (filter is not null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                body();
                passed++;
                Console.WriteLine($"[ PASS ] {name}");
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
