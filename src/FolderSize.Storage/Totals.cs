// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using FolderSize.Indexing;

namespace FolderSize.Storage;

/// <summary>
/// The five numbers kept per directory, and per contribution: known logical and allocated
/// bytes, how many contributions are unknown for each, and how many directories failed.
/// All arithmetic is checked; a value never goes negative.
/// </summary>
/// <remarks>
/// Byte sums are 128 bits wide. A sparse file claims up to its volume's maximum file size at
/// almost no cost, and counts once per hard link, so any user can push a 64-bit sum past its
/// range. The sum stays exact, so removing such a file later leaves the right total, and one
/// too large for a 64-bit size is reported as unknown (<see cref="LogicalComplete"/>).
/// </remarks>
/// <param name="Logical">Known logical bytes.</param>
/// <param name="Allocated">Known allocated bytes.</param>
/// <param name="UnknownLogical">Contributions whose logical size is unknown.</param>
/// <param name="UnknownAllocated">Contributions whose allocation is unknown.</param>
/// <param name="Failed">Directories that could not be read completely.</param>
public readonly record struct Totals(Int128 Logical, Int128 Allocated, long UnknownLogical, long UnknownAllocated, long Failed)
{
    /// <summary>Nothing.</summary>
    public static readonly Totals Zero;

    /// <summary>True when the logical total is exact and can be shown: nothing unknown, nothing failed below, and within a 64-bit size.</summary>
    public bool LogicalComplete => UnknownLogical == 0 && Failed == 0 && Logical <= long.MaxValue;

    /// <summary>The logical total to show, or null when it is not <see cref="LogicalComplete"/>.</summary>
    public long? LogicalSize => LogicalComplete ? (long)Logical : null;

    /// <summary>Adds two totals.</summary>
    /// <param name="a">The first.</param>
    /// <param name="b">The second.</param>
    /// <returns>The sum.</returns>
    public static Totals operator +(Totals a, Totals b) => new(
        checked(a.Logical + b.Logical),
        checked(a.Allocated + b.Allocated),
        checked(a.UnknownLogical + b.UnknownLogical),
        checked(a.UnknownAllocated + b.UnknownAllocated),
        checked(a.Failed + b.Failed));

    /// <summary>Subtracts <paramref name="b"/> from <paramref name="a"/>.</summary>
    /// <param name="a">The total.</param>
    /// <param name="b">What to remove.</param>
    /// <returns>The difference.</returns>
    public static Totals operator -(Totals a, Totals b) => new(
        checked(a.Logical - b.Logical),
        checked(a.Allocated - b.Allocated),
        checked(a.UnknownLogical - b.UnknownLogical),
        checked(a.UnknownAllocated - b.UnknownAllocated),
        checked(a.Failed - b.Failed));

    /// <summary>Adds two totals; named alternative to the operator.</summary>
    /// <param name="left">The first.</param>
    /// <param name="right">The second.</param>
    /// <returns>The sum.</returns>
    public static Totals Add(Totals left, Totals right) => left + right;

    /// <summary>Subtracts; named alternative to the operator.</summary>
    /// <param name="left">The total.</param>
    /// <param name="right">What to remove.</param>
    /// <returns>The difference.</returns>
    public static Totals Subtract(Totals left, Totals right) => left - right;

    /// <summary>True when no component is negative, which every stored total must satisfy.</summary>
    public bool IsValid => Logical >= 0 && Allocated >= 0 && UnknownLogical >= 0 && UnknownAllocated >= 0 && Failed >= 0;

    /// <summary>
    /// What one directory entry of an object contributes to the directory holding it
    /// (SPEC §6 via <see cref="AccountingRules"/>): files and other file reparse points
    /// their logical size, everything else nothing. A null size is unknown, never zero.
    /// Directories contribute through their own totals row, not here.
    /// </summary>
    /// <param name="kind">The object's kind.</param>
    /// <param name="logical">Its logical size, or null when unknown.</param>
    /// <param name="allocated">Its allocation, or null when unknown.</param>
    /// <returns>The contribution of one entry.</returns>
    public static Totals OfEntry(EntryKind kind, long? logical, long? allocated)
    {
        if (kind == EntryKind.Directory)
        {
            return Zero;
        }

        long knownLogical = 0;
        long unknownLogical = 0;
        if (kind is EntryKind.File or EntryKind.FileOtherReparsePoint)
        {
            if (logical is long l)
            {
                knownLogical = l;
            }
            else
            {
                unknownLogical = 1;
            }
        }

        return allocated is long a
            ? new Totals(knownLogical, a, unknownLogical, 0, 0)
            : new Totals(knownLogical, 0, unknownLogical, 1, 0);
    }
}

/// <summary>
/// Computes every directory's totals from scratch: direct contributions per directory,
/// then one pass from the leaves upward (SPEC §5.4 step 6). Used for the initial build and
/// to verify a stored index. A directory reached twice is an error; directories not
/// reachable from the root are reported as orphans and get totals of their own subtree.
/// </summary>
public sealed class TotalsCalculator
{
    private readonly Dictionary<ulong, ulong> _parentOf = [];
    private readonly Dictionary<ulong, List<ulong>> _children = [];
    private readonly Dictionary<ulong, Totals> _direct = [];

    /// <summary>Contributions whose parent is not a known directory.</summary>
    public long UnattachedEntries { get; private set; }

    /// <summary>Declares a directory and the directory holding it.</summary>
    /// <param name="directory">The directory.</param>
    /// <param name="parent">Its parent.</param>
    public void AddDirectory(ulong directory, ulong parent)
    {
        if (!_parentOf.TryAdd(directory, parent))
        {
            throw new InvalidOperationException($"Directory {directory:X16} has more than one entry.");
        }

        if (!_children.TryGetValue(parent, out List<ulong>? list))
        {
            list = [];
            _children[parent] = list;
        }

        list.Add(directory);
    }

    /// <summary>Adds a contribution directly to <paramref name="parent"/>.</summary>
    /// <param name="parent">The directory holding the entry.</param>
    /// <param name="contribution">What the entry contributes.</param>
    public void AddContribution(ulong parent, Totals contribution) =>
        _direct[parent] = (_direct.TryGetValue(parent, out Totals t) ? t : Totals.Zero) + contribution;

    /// <summary>Computes totals for every directory.</summary>
    /// <param name="root">The root directory, which has no entry of its own.</param>
    /// <returns>Totals per directory, and the directories not reachable from the root.</returns>
    public (Dictionary<ulong, Totals> Totals, List<ulong> Orphans) Compute(ulong root)
    {
        var totals = new Dictionary<ulong, Totals>(_parentOf.Count + 1);
        var reached = new HashSet<ulong>();
        PostOrder(root, totals, reached);

        var orphans = new List<ulong>();
        foreach (ulong dir in _parentOf.Keys)
        {
            if (!reached.Contains(dir))
            {
                orphans.Add(dir);
            }
        }

        // An orphan subtree still gets its own totals, computed from its topmost directory
        // (one whose parent is not a directory at all). Orphans in a cycle get none.
        foreach (ulong dir in orphans)
        {
            if (!reached.Contains(dir) && !_parentOf.ContainsKey(_parentOf[dir]))
            {
                PostOrder(dir, totals, reached);
            }
        }

        foreach (ulong parent in _direct.Keys)
        {
            if (parent != root && !_parentOf.ContainsKey(parent))
            {
                UnattachedEntries++;
            }
        }

        return (totals, orphans);
    }

    private void PostOrder(ulong start, Dictionary<ulong, Totals> totals, HashSet<ulong> reached)
    {
        var order = new List<ulong>();
        var stack = new Stack<ulong>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            ulong d = stack.Pop();
            if (!reached.Add(d))
            {
                throw new InvalidOperationException($"Directory {d:X16} is reachable twice: the directory graph is not a tree.");
            }

            order.Add(d);
            if (_children.TryGetValue(d, out List<ulong>? kids))
            {
                foreach (ulong k in kids)
                {
                    stack.Push(k);
                }
            }
        }

        for (int i = order.Count - 1; i >= 0; i--)
        {
            ulong d = order[i];
            Totals t = _direct.TryGetValue(d, out Totals own) ? own : Totals.Zero;
            if (_children.TryGetValue(d, out List<ulong>? kids))
            {
                foreach (ulong k in kids)
                {
                    t += totals[k];
                }
            }

            totals[d] = t;
        }
    }
}
