// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;

namespace FolderSize.Indexing;

/// <summary>Totals for one directory.</summary>
/// <param name="Path">Path relative to the enumeration root; empty for the root.</param>
/// <param name="FileEntries">Entries directly in this directory that are not ordinary directories.</param>
/// <param name="DirectLogical">Logical bytes of the entries directly in this directory.</param>
/// <param name="TotalLogical">Logical bytes of this directory and everything below it.</param>
/// <param name="TotalAllocated">Sum of entry allocation sizes below it, per entry: not unique disk usage.</param>
/// <param name="Complete">False when this directory or one below it could not be read completely.</param>
public readonly record struct FolderTotal(
    string Path, long FileEntries, long DirectLogical, long TotalLogical, long TotalAllocated, bool Complete);

/// <summary>A file identity seen under more than one entry whose entries disagree.</summary>
/// <param name="FileId">The file.</param>
/// <param name="Entries">How many entries named it.</param>
/// <param name="MinEndOfFile">Smallest <c>EndOfFile</c> among those entries.</param>
/// <param name="MaxEndOfFile">Largest <c>EndOfFile</c> among those entries.</param>
public readonly record struct LinkDisagreement(FileId128 FileId, int Entries, long MinEndOfFile, long MaxEndOfFile);

/// <summary>Result of aggregation.</summary>
/// <param name="Folders">Every reachable directory, the root first, then depth-first in path order.</param>
/// <param name="Failures">Directories the provider reported as failed, with their errors.</param>
/// <param name="Orphans">Directories that were recorded but are not reachable from the root.</param>
/// <param name="MultiEntryFiles">File identities that appeared under more than one entry.</param>
/// <param name="Disagreements">Multi-entry files whose entries carry different sizes: stale directory-entry copies.</param>
/// <param name="KindCounts">Entries per <see cref="EntryKind"/>.</param>
public sealed record AggregationResult(
    IReadOnlyList<FolderTotal> Folders,
    IReadOnlyList<(string Path, int Win32Error, string Detail)> Failures,
    int Orphans,
    int MultiEntryFiles,
    IReadOnlyList<LinkDisagreement> Disagreements,
    IReadOnlyDictionary<EntryKind, long> KindCounts);

/// <summary>
/// Collects entries and computes per-directory logical totals (SPEC §5.4 step 6): direct
/// sums from entries, then one bottom-up pass from the leaves, with checked arithmetic,
/// orphan detection and explicit incompleteness. A directory that failed is never shown as
/// complete, and unknown is never turned into zero.
/// </summary>
/// <remarks>Keeps one small record per directory and per file identity; meant for fixtures and the harness, not for the service.</remarks>
public sealed class FolderTotalsSink : IIndexSink
{
    private readonly Dictionary<FileId128, Node> _directories = [];
    private readonly Dictionary<FileId128, LinkGroup> _files = [];
    private readonly List<(FileId128 Id, string Path, int Error, string Detail)> _failures = [];
    private readonly Dictionary<EntryKind, long> _kinds = [];
    private FileId128 _root;
    private bool _haveRoot;

    /// <inheritdoc />
    public void OnRoot(FileId128 rootId, ulong volumeSerialNumber)
    {
        _root = rootId;
        _haveRoot = true;
        _directories[rootId] = new Node(default, string.Empty, isRoot: true);
    }

    /// <inheritdoc />
    public void OnRecord(in FsRecord record)
    {
        EntryKind kind = AccountingRules.Classify(record);
        _kinds[kind] = (_kinds.TryGetValue(kind, out long n) ? n : 0) + 1;

        Node parent = GetOrAddPlaceholder(record.ParentId);
        long contribution = AccountingRules.LogicalContribution(record);
        parent.DirectLogical = checked(parent.DirectLogical + contribution);
        parent.DirectAllocated = checked(parent.DirectAllocated + (kind == EntryKind.Directory ? 0 : record.AllocationSize));
        if (kind != EntryKind.Directory)
        {
            parent.FileEntries++;
        }

        if (kind == EntryKind.Directory)
        {
            Node child = GetOrAddPlaceholder(record.FileId);
            child.ParentId = record.ParentId;
            child.Name = new string(record.Name);
            child.Seen = true;
            parent.Children.Add(record.FileId);
        }
        else if (kind is EntryKind.File or EntryKind.FileOtherReparsePoint)
        {
            if (_files.TryGetValue(record.FileId, out LinkGroup? group))
            {
                group.Add(record.EndOfFile);
            }
            else
            {
                _files[record.FileId] = new LinkGroup(record.EndOfFile);
            }
        }
    }

    /// <inheritdoc />
    public void OnDirectoryFailure(FileId128 directoryId, ReadOnlySpan<char> relativePath, int win32Error, string detail)
    {
        GetOrAddPlaceholder(directoryId).Failed = true;
        _failures.Add((directoryId, new string(relativePath), win32Error, detail));
    }

    /// <summary>Computes the totals.</summary>
    /// <returns>Per-directory totals and diagnostics.</returns>
    public AggregationResult Compute()
    {
        if (!_haveRoot)
        {
            throw new InvalidOperationException("No root was reported.");
        }

        // Iterative post-order from the root. A directory reached twice means the parent
        // links form something other than a tree: aggregation stops with an error rather than summing twice.
        var order = new List<FileId128>(_directories.Count);
        var visited = new HashSet<FileId128>();
        var stack = new Stack<FileId128>();
        stack.Push(_root);
        while (stack.Count > 0)
        {
            FileId128 id = stack.Pop();
            if (!visited.Add(id))
            {
                throw new InvalidOperationException($"Directory {id} is reachable twice: the directory graph is not a tree.");
            }

            order.Add(id);
            Node node = _directories[id];
            for (int i = node.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(node.Children[i]);
            }
        }

        // Leaves first: reverse pre-order visits every child before its parent.
        for (int i = order.Count - 1; i >= 0; i--)
        {
            Node node = _directories[order[i]];
            node.TotalLogical = checked(node.TotalLogical + node.DirectLogical);
            node.TotalAllocated = checked(node.TotalAllocated + node.DirectAllocated);
            node.Complete &= !node.Failed;
            if (!node.IsRoot)
            {
                Node parent = _directories[node.ParentId];
                parent.TotalLogical = checked(parent.TotalLogical + node.TotalLogical);
                parent.TotalAllocated = checked(parent.TotalAllocated + node.TotalAllocated);
                parent.Complete &= node.Complete;
            }
        }

        var folders = new List<FolderTotal>(order.Count);
        var paths = new Dictionary<FileId128, string>(order.Count);
        foreach (FileId128 id in order)
        {
            Node node = _directories[id];
            string path = node.IsRoot ? string.Empty
                : paths[node.ParentId].Length == 0 ? node.Name : string.Concat(paths[node.ParentId], "\\", node.Name);
            paths[id] = path;
            folders.Add(new FolderTotal(path, node.FileEntries, node.DirectLogical, node.TotalLogical, node.TotalAllocated, node.Complete));
        }

        var disagreements = new List<LinkDisagreement>();
        int multi = 0;
        foreach ((FileId128 id, LinkGroup group) in _files)
        {
            if (group.Entries > 1)
            {
                multi++;
                if (group.Min != group.Max)
                {
                    disagreements.Add(new LinkDisagreement(id, group.Entries, group.Min, group.Max));
                }
            }
        }

        var failures = new List<(string, int, string)>(_failures.Count);
        foreach ((FileId128 _, string path, int error, string detail) in _failures)
        {
            failures.Add((path, error, detail));
        }

        int orphans = 0;
        foreach ((FileId128 id, Node node) in _directories)
        {
            if (!visited.Contains(id) && (node.Seen || node.IsRoot))
            {
                orphans++;
            }
        }

        return new AggregationResult(folders, failures, orphans, multi, disagreements, new Dictionary<EntryKind, long>(_kinds));
    }

    private Node GetOrAddPlaceholder(FileId128 id)
    {
        if (!_directories.TryGetValue(id, out Node? node))
        {
            node = new Node(default, string.Empty, isRoot: false);
            _directories[id] = node;
        }

        return node;
    }

    private sealed class Node(FileId128 parentId, string name, bool isRoot)
    {
        public FileId128 ParentId { get; set; } = parentId;

        public string Name { get; set; } = name;

        public bool IsRoot { get; } = isRoot;

        public bool Seen { get; set; }

        public bool Failed { get; set; }

        public bool Complete { get; set; } = true;

        public long FileEntries { get; set; }

        public long DirectLogical { get; set; }

        public long DirectAllocated { get; set; }

        public long TotalLogical { get; set; }

        public long TotalAllocated { get; set; }

        public List<FileId128> Children { get; } = [];
    }

    private sealed class LinkGroup(long endOfFile)
    {
        public int Entries { get; private set; } = 1;

        public long Min { get; private set; } = endOfFile;

        public long Max { get; private set; } = endOfFile;

        public void Add(long endOfFile)
        {
            Entries++;
            Min = Math.Min(Min, endOfFile);
            Max = Math.Max(Max, endOfFile);
        }
    }
}
