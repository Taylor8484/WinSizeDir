// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace FolderSize.Tests.Shared;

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
