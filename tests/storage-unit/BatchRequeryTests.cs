// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using FolderSize.Indexing;
using FolderSize.Tests.Shared;

namespace FolderSize.Storage.Tests;

/// <summary>Splitting a failed re-query, with a simulated reader.</summary>
internal static class BatchRequeryTests
{
    private const int BatchSize = 20_000;

    public static IEnumerable<(string, Action)> All()
    {
        yield return (nameof(HealthyBatchIsOneCall), HealthyBatchIsOneCall);
        yield return (nameof(OneBadFileFailsAlone), OneBadFileFailsAlone);
        yield return (nameof(OversizedEntryIsIsolated), OversizedEntryIsIsolated);
        yield return (nameof(VolumeFailureIsNotSplit), VolumeFailureIsNotSplit);
        yield return (nameof(FailedCallsAreBounded), FailedCallsAreBounded);
        yield return (nameof(UnexpectedErrorsPropagate), UnexpectedErrorsPropagate);
    }

    private static (BatchRequeryResult Result, int Calls) Run(Func<ulong, bool> bad, Func<Exception> error)
    {
        int calls = 0;
        ulong[] identities = [.. Enumerable.Range(100, BatchSize).Select(i => (ulong)i)];
        BatchRequeryResult r = BatchRequery.Read(identities, group =>
        {
            calls++;
            return group.Any(bad) ? throw error() : [.. group.Select(CurrentState.Deleted)];
        });

        // Whatever happened, every identity is accounted for exactly once.
        Check.True(r.States.Select(s => s.Reference).Concat(r.Failed.Keys).Order().SequenceEqual(identities));
        return (r, calls);
    }

    private static InvalidOperationException Malformed() => new("malformed");

    private static void HealthyBatchIsOneCall()
    {
        (BatchRequeryResult r, int calls) = Run(_ => false, Malformed);
        Check.Equal(0, r.Failed.Count);
        Check.Equal(1, calls);
        Check.Equal(0, BatchRequery.Read([], _ => throw Malformed()).States.Count);
    }

    private static void OneBadFileFailsAlone()
    {
        foreach (ulong bad in new ulong[] { 100, 7_777, 100 + BatchSize - 1 })
        {
            (BatchRequeryResult r, int calls) = Run(id => id == bad, Malformed);
            Check.Equal(bad, r.Failed.Keys.Single());
            Check.Equal("malformed", r.Failed[bad]);
            Check.True(calls <= 31); // 16 failed calls at most, and one good call beside each split.
        }
    }

    private static void OversizedEntryIsIsolated()
    {
        (BatchRequeryResult r, int _) = Run(id => id == 500, () => new FileLayoutUnsupportedException("too large", new Win32Exception(234)));
        Check.Equal(500UL, r.Failed.Keys.Single());
    }

    private static void VolumeFailureIsNotSplit()
    {
        foreach (Exception e in new Exception[] { new Win32Exception(21), new FileLayoutUnsupportedException("not supported", new Win32Exception(1)) })
        {
            (BatchRequeryResult r, int calls) = Run(_ => true, () => e);
            Check.Equal(BatchSize, r.Failed.Count);
            Check.Equal(1, calls);
        }
    }

    private static void FailedCallsAreBounded()
    {
        (BatchRequeryResult r, int calls) = Run(_ => true, Malformed);
        Check.Equal(BatchSize, r.Failed.Count);
        Check.Equal(BatchRequery.MaxFailedCalls, calls);
    }

    private static void UnexpectedErrorsPropagate() =>
        Check.Throws<NotSupportedException>(() => Run(_ => true, () => new NotSupportedException()));
}
