// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Threading;
using FolderSize.Indexing;

namespace FolderSize.Storage;

/// <summary>One name of a file: the directory holding it and the name in that directory.</summary>
/// <param name="Parent">The directory's file reference.</param>
/// <param name="Name">The name.</param>
public readonly record struct Link(ulong Parent, string Name);

/// <summary>
/// The current state of one file identity, read from the volume (a re-query, SPEC §5.3,
/// §7). Either the file exists, with all of its names, or its deletion is confirmed. A
/// transient read failure is never represented here: it is an exception, and nothing is
/// applied.
/// </summary>
/// <param name="Reference">The file reference.</param>
/// <param name="Exists">False only when the deletion is confirmed.</param>
/// <param name="Kind">The accounting kind.</param>
/// <param name="Attributes">Win32 attributes.</param>
/// <param name="ReparseTag">Reparse tag, or 0.</param>
/// <param name="Logical">Logical size, or null when unknown.</param>
/// <param name="Allocated">Allocation, or null when unknown.</param>
/// <param name="Links">Every name of the file; empty when deleted.</param>
public sealed record CurrentState(
    ulong Reference, bool Exists, EntryKind Kind, uint Attributes, uint ReparseTag, long? Logical, long? Allocated, IReadOnlyList<Link> Links)
{
    /// <summary>A confirmed deletion of <paramref name="reference"/>.</summary>
    /// <param name="reference">The file reference.</param>
    /// <returns>The state.</returns>
    public static CurrentState Deleted(ulong reference) => new(reference, false, EntryKind.File, 0, 0, null, null, []);

    /// <summary>
    /// Reads the current state of <paramref name="references"/> with the file layout
    /// re-query. A reference the query does not return is not in use any more (its record
    /// is free or now holds a file with another sequence number), which is a confirmed
    /// deletion. If the query itself fails, the exception propagates and nothing is returned.
    /// </summary>
    /// <param name="provider">The file layout provider.</param>
    /// <param name="volumeRoot">The volume root, such as <c>R:\</c>.</param>
    /// <param name="references">The file references to read.</param>
    /// <returns>One state per distinct reference.</returns>
    public static List<CurrentState> Read(FileLayoutProvider provider, string volumeRoot, IReadOnlyCollection<ulong> references)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(references);
        var distinct = new SortedSet<ulong>(references);
        var collector = new Collector();
        if (distinct.Count > 0)
        {
            provider.Requery(volumeRoot, [.. distinct], collector, CancellationToken.None);
        }

        var states = new List<CurrentState>(distinct.Count);
        foreach (ulong reference in distinct)
        {
            states.Add(collector.States.TryGetValue(reference, out CurrentState? s) ? s : Deleted(reference));
        }

        Interlocked.Add(ref _totalDuplicateNames, collector.DuplicateNames);
        return states;
    }

    /// <summary>How many times, in this process, a re-query reported the same name of a file twice.</summary>
    public static long TotalDuplicateNames => Interlocked.Read(ref _totalDuplicateNames);

    // Re-queries for different volumes run on different threads.
    private static long _totalDuplicateNames;

    private sealed class Collector : IIndexSink
    {
        public Dictionary<ulong, CurrentState> States { get; } = [];

        public long DuplicateNames { get; private set; }

        public void OnRoot(FileId128 rootId, ulong volumeSerialNumber)
        {
        }

        public void OnRecord(in FsRecord record)
        {
            ulong reference = FileReferences.FromFileId128(record.FileId);
            var link = new Link(FileReferences.FromFileId128(record.ParentId), new string(record.Name));
            if (States.TryGetValue(reference, out CurrentState? s))
            {
                // The same name reported twice for one file is one directory entry.
                var links = (List<Link>)s.Links;
                if (links.Contains(link))
                {
                    DuplicateNames++;
                }
                else
                {
                    links.Add(link);
                }

                return;
            }

            EntryKind kind = AccountingRules.Classify(record);
            bool directory = kind == EntryKind.Directory;
            States[reference] = new CurrentState(reference, true, kind, record.Attributes, record.ReparseTag,
                directory ? 0 : record.EndOfFile, directory ? 0 : record.AllocationSize, new List<Link> { link });
        }

        public void OnDirectoryFailure(FileId128 directoryId, ReadOnlySpan<char> relativePath, int win32Error, string detail)
        {
        }
    }
}
