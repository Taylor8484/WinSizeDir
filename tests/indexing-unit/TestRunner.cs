// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace FolderSize.Indexing.Tests;

/// <summary>A failed check inside a test.</summary>
internal sealed class CheckFailedException : Exception
{
    public CheckFailedException(string message)
        : base(message)
    {
    }

    public CheckFailedException()
    {
    }

    public CheckFailedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Assertions; each throws <see cref="CheckFailedException"/> with the caller's line.</summary>
internal static class Check
{
    public static void True(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null, [CallerLineNumber] int line = 0)
    {
        if (!condition)
        {
            throw new CheckFailedException(string.Create(CultureInfo.InvariantCulture, $"line {line}: {expression}"));
        }
    }

    public static void Equal<T>(T expected, T actual, [CallerArgumentExpression(nameof(actual))] string? expression = null, [CallerLineNumber] int line = 0)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new CheckFailedException(string.Create(CultureInfo.InvariantCulture, $"line {line}: {expression} was {actual}, expected {expected}"));
        }
    }

    public static void Throws<TException>(Action action, [CallerArgumentExpression(nameof(action))] string? expression = null, [CallerLineNumber] int line = 0)
        where TException : Exception
    {
        ArgumentNullException.ThrowIfNull(action);
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new CheckFailedException(string.Create(CultureInfo.InvariantCulture, $"line {line}: {expression} did not throw {typeof(TException).Name}"));
    }
}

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
