// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using FolderSize.Indexing;

namespace FolderSize.Storage;

/// <summary>What a re-query of one batch produced.</summary>
/// <param name="States">The states that were read.</param>
/// <param name="Failed">The identities that could not be read, with the reason.</param>
internal sealed record BatchRequeryResult(List<CurrentState> States, Dictionary<ulong, string> Failed);

/// <summary>
/// Re-queries a batch so that one unreadable file does not fail every identity read with it.
/// The layout query is all-or-nothing per call; when a call fails because of what it returned,
/// the batch is halved until the files responsible are alone.
/// </summary>
internal static class BatchRequery
{
    /// <summary>
    /// Failed calls allowed per batch. Isolating one file in the largest batch (20,000) takes
    /// at most 16. When the limit is reached, the groups not read yet fail whole, so a volume
    /// on which every call fails costs a bounded number of calls.
    /// </summary>
    public const int MaxFailedCalls = 64;

    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorMoreData = 234;

    /// <summary>Reads <paramref name="identities"/>, splitting after a failure that one file can cause.</summary>
    /// <param name="identities">The distinct identities to read.</param>
    /// <param name="read">Reads one group; returns one state per identity or throws.</param>
    /// <returns>Every identity, either as a state or as a failure.</returns>
    public static BatchRequeryResult Read(IReadOnlyCollection<ulong> identities, Func<ArraySegment<ulong>, List<CurrentState>> read)
    {
        ArgumentNullException.ThrowIfNull(identities);
        ArgumentNullException.ThrowIfNull(read);
        var result = new BatchRequeryResult([], []);
        if (identities.Count == 0)
        {
            return result;
        }

        ulong[] all = [.. identities];
        Array.Sort(all);
        var groups = new Stack<ArraySegment<ulong>>();
        groups.Push(all);
        int failedCalls = 0;
        string lastError = string.Empty;
        while (groups.TryPop(out ArraySegment<ulong> group))
        {
            if (failedCalls >= MaxFailedCalls)
            {
                Fail(group, lastError);
                continue;
            }

            try
            {
                result.States.AddRange(read(group));
            }
            catch (Exception e) when (e is FileLayoutUnsupportedException or Win32Exception or IOException or InvalidOperationException)
            {
                failedCalls++;
                lastError = e.Message;
                if (group.Count == 1 || !OneFileCanCause(e))
                {
                    Fail(group, e.Message);
                    continue;
                }

                int half = group.Count / 2;
                groups.Push(group[half..]);
                groups.Push(group[..half]);
            }
        }

        return result;

        void Fail(ArraySegment<ulong> group, string reason)
        {
            foreach (ulong reference in group)
            {
                result.Failed.Add(reference, reason);
            }
        }
    }

    /// <summary>
    /// True for output the parser rejected and for an entry larger than the largest buffer.
    /// Anything else (the volume cannot be opened, the query is not supported) fails for every
    /// group alike, so splitting would only repeat it.
    /// </summary>
    private static bool OneFileCanCause(Exception e) =>
        e is InvalidOperationException
        || e is FileLayoutUnsupportedException { InnerException: Win32Exception { NativeErrorCode: ErrorInsufficientBuffer or ErrorMoreData } };
}
