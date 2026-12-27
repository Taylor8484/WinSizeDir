// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FolderSize.Indexing;
using Microsoft.Data.Sqlite;

namespace FolderSize.Storage;

/// <summary>An identity whose current state could not be read, to be retried.</summary>
/// <param name="Reference">The identity.</param>
/// <param name="Parent">The directory the journal named for it; its totals become incomplete.</param>
/// <param name="Error">Why the re-query failed.</param>
/// <param name="NextAttemptUtc">When to retry.</param>
public readonly record struct PendingFailure(ulong Reference, ulong Parent, string Error, DateTime NextAttemptUtc);

/// <summary>A stored pending identity.</summary>
/// <param name="Reference">The identity.</param>
/// <param name="Parent">The directory whose totals it marks incomplete.</param>
/// <param name="Attempts">Re-queries tried so far.</param>
/// <param name="NextAttemptUtc">When it is due.</param>
public readonly record struct PendingItem(ulong Reference, ulong Parent, long Attempts, DateTime NextAttemptUtc);

/// <summary>Counts from one <see cref="IndexStore.Apply"/>.</summary>
/// <param name="States">States applied.</param>
/// <param name="TotalsRowsUpdated">Ancestor totals rows changed.</param>
/// <param name="UnattachedLinks">Links whose parent is not a known directory; stored, but they count nowhere.</param>
/// <param name="OrphanedEntries">Entries left under a directory whose deletion was applied.</param>
/// <param name="Deferred">Directory states not applied in this batch and kept pending: an impossible name count, or a move that waits for an unresolved directory.</param>
public readonly record struct ApplyResult(long States, long TotalsRowsUpdated, long UnattachedLinks, long OrphanedEntries, long Deferred);

/// <summary>
/// A published index of one volume, opened by its single writer. <see cref="Apply"/> is the
/// state-based update of SPEC §7: the journal (Phase 2) says which files to look at, a
/// re-query reads their current state, and the difference against the stored state is
/// applied to objects, entries, every affected ancestor total and the checkpoint in one
/// transaction. Applying the same states again changes nothing.
/// </summary>
public sealed class IndexStore : IDisposable
{
    private const int MaxDepth = 65_536;

    private readonly SqliteConnection _db;

    private IndexStore(SqliteConnection db, ulong root)
    {
        _db = db;
        Root = root;
    }

    /// <summary>The root directory's reference.</summary>
    public ulong Root { get; }

    /// <summary>The provider name recorded when the index was built.</summary>
    public string? Provider => Sqlite.GetMeta(_db, Schema.Keys.Provider);

    /// <summary>The stored checkpoint value.</summary>
    public long Checkpoint => long.Parse(Sqlite.GetMeta(_db, Schema.Keys.Checkpoint) ?? "0", CultureInfo.InvariantCulture);

    /// <summary>Opens a ready index of the current schema.</summary>
    /// <param name="path">The database file.</param>
    /// <returns>The store.</returns>
    /// <exception cref="InvalidDataException">The database is not a ready index of this schema and accounting version.</exception>
    public static IndexStore Open(string path)
    {
        SqliteConnection db = Sqlite.Open(path, SqliteOpenMode.ReadWrite);
        try
        {
            if (Sqlite.GetMeta(db, Schema.Keys.Status) != Schema.Status.Ready
                || Sqlite.GetMeta(db, Schema.Keys.SchemaVersion) != Sqlite.Text(Schema.Version)
                || Sqlite.GetMeta(db, Schema.Keys.AccountingVersion) != Sqlite.Text(Schema.AccountingVersion))
            {
                throw new InvalidDataException($"{path} is not a ready index of schema {Schema.Version}; rebuild it.");
            }

            return new IndexStore(db, IndexReader.Root(db));
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    /// <summary>The stored totals of a directory, or null when it is not a directory of the index.</summary>
    /// <param name="directory">The directory reference.</param>
    /// <returns>Its totals or null.</returns>
    public Totals? GetTotals(ulong directory) => IndexReader.ReadTotals(_db, null, directory);

    /// <summary>
    /// Finds a directory by its path relative to the root, by walking stored names
    /// (case-insensitive, as NTFS names are by default). For tests and diagnostics; the
    /// index stores no paths.
    /// </summary>
    /// <param name="relativePath">Path below the root, components separated by '\'; empty for the root.</param>
    /// <returns>The directory reference, or null when a component is not found.</returns>
    public ulong? Resolve(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        ulong current = Root;
        foreach (string part in relativePath.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            using SqliteCommand c = _db.CreateCommand();
            c.CommandText = "SELECT e.ref FROM entries e JOIN totals t ON t.dir = e.ref WHERE e.parent = $p AND e.name = $n COLLATE NOCASE";
            c.Parameters.AddWithValue("$p", FileReferences.ToStored(current));
            c.Parameters.AddWithValue("$n", part);
            if (c.ExecuteScalar() is not long next)
            {
                return null;
            }

            current = FileReferences.FromStored(next);
        }

        return current;
    }

    /// <summary>The entries stored directly under <paramref name="directory"/>, for diagnostics.</summary>
    /// <param name="directory">The directory reference.</param>
    /// <returns>Each entry's reference, name, kind, and stored logical and allocated size (null when unknown or no object).</returns>
    public List<(ulong Reference, string Name, EntryKind? Kind, long? Logical, long? Allocated)> EntriesUnder(ulong directory)
    {
        using SqliteCommand c = _db.CreateCommand();
        c.CommandText = "SELECT e.ref, e.name, o.kind, o.logical_size, o.allocated FROM entries e LEFT JOIN objects o ON o.ref = e.ref WHERE e.parent = $p ORDER BY e.name";
        c.Parameters.AddWithValue("$p", FileReferences.ToStored(directory));
        using SqliteDataReader r = c.ExecuteReader();
        var list = new List<(ulong, string, EntryKind?, long?, long?)>();
        while (r.Read())
        {
            list.Add((FileReferences.FromStored(r.GetInt64(0)), r.GetString(1), r.IsDBNull(2) ? null : (EntryKind)r.GetInt64(2),
                r.IsDBNull(3) ? null : r.GetInt64(3), r.IsDBNull(4) ? null : r.GetInt64(4)));
        }

        return list;
    }

    /// <summary>The pending identities marked on <paramref name="directory"/> and whether it is recorded as failed, for diagnostics.</summary>
    /// <param name="directory">The directory reference.</param>
    /// <returns>Pending identities and the failure flag.</returns>
    public (List<ulong> Pending, bool Failed) MarkersOn(ulong directory)
    {
        var pending = new List<ulong>();
        using (SqliteCommand c = _db.CreateCommand())
        {
            c.CommandText = "SELECT ref FROM pending WHERE parent = $p";
            c.Parameters.AddWithValue("$p", FileReferences.ToStored(directory));
            using SqliteDataReader r = c.ExecuteReader();
            while (r.Read())
            {
                pending.Add(FileReferences.FromStored(r.GetInt64(0)));
            }
        }

        using SqliteCommand f = _db.CreateCommand();
        f.CommandText = "SELECT COUNT(*) FROM failed_directories WHERE dir = $p";
        f.Parameters.AddWithValue("$p", FileReferences.ToStored(directory));
        return (pending, (long)f.ExecuteScalar()! > 0);
    }

    /// <summary>Every directory's stored totals.</summary>
    /// <returns>Totals by directory reference.</returns>
    public Dictionary<ulong, Totals> AllTotals()
    {
        var result = new Dictionary<ulong, Totals>();
        using SqliteCommand c = _db.CreateCommand();
        c.CommandText = "SELECT dir, logical_total, allocated_total, unknown_logical, unknown_allocated, failed FROM totals";
        using SqliteDataReader r = c.ExecuteReader();
        while (r.Read())
        {
            result[FileReferences.FromStored(r.GetInt64(0))] = new Totals(r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5));
        }

        return result;
    }

    /// <summary>Recomputes every total from the stored rows and compares (the index invariant).</summary>
    /// <returns>The comparison.</returns>
    public VerifyResult Verify() => IndexReader.Verify(_db);

    /// <summary>The journal identity the checkpoint belongs to, or null when none is recorded.</summary>
    public ulong? JournalId =>
        Sqlite.GetMeta(_db, Schema.Keys.JournalId) is string s ? ulong.Parse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture) : null;

    /// <summary>Records the journal identity and checkpoint together (an initial build, before publish).</summary>
    /// <param name="journalId">The journal identity.</param>
    /// <param name="checkpoint">The next USN to read.</param>
    public void SetJournal(ulong journalId, long checkpoint)
    {
        using SqliteTransaction tx = _db.BeginTransaction();
        Sqlite.SetMeta(_db, Schema.Keys.JournalId, journalId.ToString("X16", CultureInfo.InvariantCulture), tx);
        Sqlite.SetMeta(_db, Schema.Keys.Checkpoint, Sqlite.Text(checkpoint), tx);
        tx.Commit();
    }

    /// <summary>Pending identities due at <paramref name="nowUtc"/>, oldest first.</summary>
    /// <param name="nowUtc">The current time.</param>
    /// <param name="limit">At most this many.</param>
    /// <returns>The due items.</returns>
    public List<PendingItem> DuePending(DateTime nowUtc, int limit)
    {
        using SqliteCommand c = _db.CreateCommand();
        c.CommandText = "SELECT ref, parent, attempts, next_attempt FROM pending WHERE next_attempt <= $now ORDER BY next_attempt LIMIT $limit";
        c.Parameters.AddWithValue("$now", nowUtc.Ticks);
        c.Parameters.AddWithValue("$limit", limit);
        using SqliteDataReader r = c.ExecuteReader();
        var items = new List<PendingItem>();
        while (r.Read())
        {
            items.Add(new PendingItem(FileReferences.FromStored(r.GetInt64(0)), FileReferences.FromStored(r.GetInt64(1)), r.GetInt64(2), new DateTime(r.GetInt64(3), DateTimeKind.Utc)));
        }

        return items;
    }

    /// <summary>How many identities are pending.</summary>
    public long PendingCount => IndexReader.Count(_db, "pending");

    /// <summary>Applies current states and sets the checkpoint, in one transaction.</summary>
    /// <param name="states">Current states, at most one per reference.</param>
    /// <param name="checkpoint">The checkpoint value to store with them.</param>
    /// <param name="failures">
    /// Identities whose re-query failed in this batch. They are stored as pending and mark
    /// their directory incomplete; a later state for the same identity resolves them.
    /// </param>
    /// <returns>Counts.</returns>
    public ApplyResult Apply(IReadOnlyList<CurrentState> states, long checkpoint, IReadOnlyList<PendingFailure>? failures = null)
    {
        ArgumentNullException.ThrowIfNull(states);
        failures ??= [];
        var stateReferences = new HashSet<ulong>(states.Select(s => s.Reference));
        if (stateReferences.Count != states.Count)
        {
            throw new ArgumentException("More than one state for the same reference.", nameof(states));
        }

        if (failures.Any(f => stateReferences.Contains(f.Reference)))
        {
            throw new ArgumentException("An identity cannot both have a state and have failed in one batch.", nameof(failures));
        }

        using SqliteTransaction tx = _db.BeginTransaction();
        var run = new Run(_db, tx, Root);

        // A state read now supersedes any earlier failure for the same identity.
        foreach (CurrentState s in states)
        {
            run.ResolvePending(s.Reference);
        }

        // Order: directories that exist (parents before children, so a new parent exists
        // before anything is placed in it), then every non-directory, then deleted
        // directories, deepest first, after their contents have been removed.
        var stored = states.ToDictionary(s => s.Reference, s => run.LoadObject(s.Reference));
        var presentDirectories = states.Where(s => s.Exists && s.Kind == EntryKind.Directory).ToList();
        var others = states.Where(s => !(s.Exists && s.Kind == EntryKind.Directory) && !(!s.Exists && stored[s.Reference]?.Kind == EntryKind.Directory)).ToList();
        var deletedDirectories = states.Where(s => !s.Exists && stored[s.Reference]?.Kind == EntryKind.Directory)
            .OrderByDescending(s => run.Depth(s.Reference)).ToList();

        // Repeat until no directory can be applied: a directory waits while its new parent is
        // also in this batch and not applied yet, or while, in the stored tree, its new parent
        // still lies below it (another directory in the batch may resolve that).
        // A directory has exactly one name. A re-query that reports another number caught the
        // directory mid-change; it is retried like a failed re-query, never applied.
        var deferred = new List<PendingFailure>();
        foreach (CurrentState s in presentDirectories.Where(s => s.Links.Count != 1))
        {
            deferred.Add(new PendingFailure(s.Reference, s.Links.Count > 0 ? s.Links[0].Parent : Root, $"the re-query reported {s.Links.Count} names for a directory", DateTime.UtcNow));
        }

        presentDirectories.RemoveAll(s => s.Links.Count != 1);

        // `waiting` holds the references still to apply, so "is the parent also in this batch
        // and not applied yet" is one lookup, not a scan of the list for every directory.
        var waiting = new HashSet<ulong>(presentDirectories.Select(s => s.Reference));
        while (presentDirectories.Count > 0)
        {
            List<CurrentState> remaining = [];
            foreach (CurrentState s in presentDirectories)
            {
                ulong parent = s.Links[0].Parent;
                if ((run.IsDirectory(parent) || !waiting.Contains(parent)) && run.ApplyDirectory(s, stored[s.Reference]))
                {
                    waiting.Remove(s.Reference);
                }
                else
                {
                    remaining.Add(s);
                }
            }

            if (remaining.Count == presentDirectories.Count)
            {
                if (remaining.All(s => waiting.Contains(s.Links[0].Parent)))
                {
                    throw new InvalidDataException("The directories in this batch form a cycle.");
                }

                // What is left waits on directories outside this batch: it becomes pending.
                foreach (CurrentState s in remaining)
                {
                    deferred.Add(new PendingFailure(s.Reference, s.Links[0].Parent, "the move waits for an unresolved directory above it", DateTime.UtcNow));
                }

                break;
            }

            presentDirectories = remaining;
        }

        foreach (CurrentState s in others)
        {
            run.ApplyFile(s, stored[s.Reference]);
        }

        foreach (CurrentState s in deletedDirectories)
        {
            run.DeleteDirectory(s.Reference);
        }

        foreach (PendingFailure f in failures.Concat(deferred))
        {
            run.AddPending(f);
        }

        Sqlite.SetMeta(_db, Schema.Keys.Checkpoint, Sqlite.Text(checkpoint), tx);
        tx.Commit();
        return new ApplyResult(states.Count, run.TotalsUpdated, run.Unattached, run.Orphaned, deferred.Count);
    }

    /// <inheritdoc />
    public void Dispose() => _db.Dispose();

    private sealed record StoredObject(EntryKind Kind, long? Logical, long? Allocated);

    /// <summary>One update transaction.</summary>
    private sealed class Run(SqliteConnection db, SqliteTransaction tx, ulong root)
    {
        public long TotalsUpdated { get; private set; }

        public long Unattached { get; private set; }

        public long Orphaned { get; private set; }

        public StoredObject? LoadObject(ulong reference)
        {
            using SqliteCommand c = Command("SELECT kind, logical_size, allocated FROM objects WHERE ref = $r");
            c.Parameters.AddWithValue("$r", FileReferences.ToStored(reference));
            using SqliteDataReader r = c.ExecuteReader();
            return r.Read()
                ? new StoredObject((EntryKind)r.GetInt64(0), r.IsDBNull(1) ? null : r.GetInt64(1), r.IsDBNull(2) ? null : r.GetInt64(2))
                : null;
        }

        public bool IsDirectory(ulong reference) => reference == root || IndexReader.ReadTotals(db, tx, reference) is not null;

        public int Depth(ulong directory)
        {
            int depth = 0;
            ulong d = directory;
            while (d != root && ParentOf(d) is ulong p)
            {
                d = p;
                if (++depth > MaxDepth)
                {
                    throw new InvalidDataException("The directory chain is longer than the limit; the stored tree has a cycle.");
                }
            }

            return depth;
        }

        /// <summary>Applies a present directory; false when it must wait (see the cycle check).</summary>
        public bool ApplyDirectory(CurrentState s, StoredObject? old)
        {
            if (old is not null && old.Kind != EntryKind.Directory)
            {
                ApplyFile(CurrentState.Deleted(s.Reference), old); // Same reference changed type: remove the file first.
                old = null;
            }

            Link link = s.Links[0];
            if (!IsDirectory(link.Parent))
            {
                Unattached++;
            }

            if (old is null)
            {
                // Entries may already point at this directory: children applied while its own
                // re-query was pending. The new directory adopts their totals, and its
                // ancestors gain them, so the tree matches a recomputation.
                Totals adopted = ChildrenTotals(s.Reference);
                UpsertObject(s);
                using (SqliteCommand t = Command("INSERT INTO totals (dir, logical_total, allocated_total, unknown_logical, unknown_allocated, failed) VALUES ($d, $l, $a, $ul, $ua, $f)"))
                {
                    IndexBuilder.AddParameters(t, "$d", "$l", "$a", "$ul", "$ua", "$f");
                    IndexReader.SetTotals(t, s.Reference, adopted);
                    t.ExecuteNonQuery();
                }

                ReplaceLinks(s.Reference, s.Links);
                Propagate(link.Parent, adopted);
                return true;
            }

            ulong? oldParent = ParentOf(s.Reference);
            if (oldParent == link.Parent)
            {
                UpsertObject(s);
                ReplaceLinks(s.Reference, s.Links); // A rename in place moves no bytes.
                return true;
            }

            // In the stored tree, the new parent may lie below this directory. The file system
            // never allows that, so the stored tree is behind: a directory between them has a
            // pending state. This move waits until that resolves.
            for (ulong? a = link.Parent; a is ulong x && x != root; a = ParentOf(x))
            {
                if (x == s.Reference)
                {
                    return false;
                }
            }

            // A move: the whole subtree's totals leave the old ancestors and join the new ones.
            UpsertObject(s);
            Totals subtree = IndexReader.ReadTotals(db, tx, s.Reference) ?? Totals.Zero;
            if (oldParent is ulong op)
            {
                Propagate(op, Totals.Zero - subtree);
            }

            ReplaceLinks(s.Reference, s.Links);
            Propagate(link.Parent, subtree);
            return true;
        }

        public void ApplyFile(CurrentState s, StoredObject? old)
        {
            Totals before = old is null ? Totals.Zero : Totals.OfEntry(old.Kind, old.Logical, old.Allocated);
            Totals after = s.Exists ? Totals.OfEntry(s.Kind, s.Logical, s.Allocated) : Totals.Zero;
            foreach (Link l in LoadLinks(s.Reference))
            {
                Propagate(l.Parent, Totals.Zero - before);
            }

            foreach (Link l in s.Links)
            {
                Propagate(l.Parent, after);
            }

            ReplaceLinks(s.Reference, s.Links);
            if (s.Exists)
            {
                UpsertObject(s);
            }
            else
            {
                using SqliteCommand d = Command("DELETE FROM objects WHERE ref = $r");
                d.Parameters.AddWithValue("$r", FileReferences.ToStored(s.Reference));
                d.ExecuteNonQuery();
            }
        }

        public void ResolvePending(ulong reference)
        {
            using SqliteCommand c = Command("SELECT parent FROM pending WHERE ref = $r");
            c.Parameters.AddWithValue("$r", FileReferences.ToStored(reference));
            if (c.ExecuteScalar() is not long parent)
            {
                return;
            }

            Propagate(FileReferences.FromStored(parent), Totals.Zero - IndexReader.PendingMarker);
            using SqliteCommand d = Command("DELETE FROM pending WHERE ref = $r");
            d.Parameters.AddWithValue("$r", FileReferences.ToStored(reference));
            d.ExecuteNonQuery();
        }

        public void AddPending(PendingFailure f)
        {
            using (SqliteCommand bump = Command("UPDATE pending SET attempts = attempts + 1, next_attempt = $next, last_error = $e WHERE ref = $r"))
            {
                bump.Parameters.AddWithValue("$r", FileReferences.ToStored(f.Reference));
                bump.Parameters.AddWithValue("$next", f.NextAttemptUtc.Ticks);
                bump.Parameters.AddWithValue("$e", f.Error);
                if (bump.ExecuteNonQuery() == 1)
                {
                    return; // Already pending: it already marks its directory incomplete.
                }
            }

            // The marker goes on the directory the journal named, or on the root when that
            // directory is not in the index, so some total always shows the gap.
            ulong parent = IsDirectory(f.Parent) ? f.Parent : root;
            using SqliteCommand insert = Command("INSERT INTO pending (ref, parent, attempts, next_attempt, last_error) VALUES ($r, $p, 1, $next, $e)");
            insert.Parameters.AddWithValue("$r", FileReferences.ToStored(f.Reference));
            insert.Parameters.AddWithValue("$p", FileReferences.ToStored(parent));
            insert.Parameters.AddWithValue("$next", f.NextAttemptUtc.Ticks);
            insert.Parameters.AddWithValue("$e", f.Error);
            insert.ExecuteNonQuery();
            Propagate(parent, IndexReader.PendingMarker);
        }

        public void DeleteDirectory(ulong directory)
        {
            Totals subtree = IndexReader.ReadTotals(db, tx, directory) ?? Totals.Zero;
            if (ParentOf(directory) is ulong parent)
            {
                Propagate(parent, Totals.Zero - subtree);
            }

            // Pending identities marked on this directory move to the root, so the gap stays visible.
            using (SqliteCommand moved = Command("UPDATE pending SET parent = $root WHERE parent = $r"))
            {
                moved.Parameters.AddWithValue("$r", FileReferences.ToStored(directory));
                moved.Parameters.AddWithValue("$root", FileReferences.ToStored(root));
                int n = moved.ExecuteNonQuery();
                for (int i = 0; i < n; i++)
                {
                    Propagate(root, IndexReader.PendingMarker);
                }
            }

            using (SqliteCommand count = Command("SELECT COUNT(*) FROM entries WHERE parent = $r"))
            {
                count.Parameters.AddWithValue("$r", FileReferences.ToStored(directory));
                Orphaned += (long)count.ExecuteScalar()!;
            }

            ReplaceLinks(directory, []);
            foreach (string sql in new[] { "DELETE FROM objects WHERE ref = $r", "DELETE FROM totals WHERE dir = $r", "DELETE FROM failed_directories WHERE dir = $r" })
            {
                using SqliteCommand d = Command(sql);
                d.Parameters.AddWithValue("$r", FileReferences.ToStored(directory));
                d.ExecuteNonQuery();
            }
        }

        /// <summary>Adds <paramref name="delta"/> to <paramref name="start"/> and every ancestor up to the root.</summary>
        private void Propagate(ulong start, Totals delta)
        {
            if (delta == Totals.Zero)
            {
                return;
            }

            if (!IsDirectory(start))
            {
                Unattached++;
                return;
            }

            using SqliteCommand update = Command(
                "UPDATE totals SET logical_total = logical_total + $l, allocated_total = allocated_total + $a, " +
                "unknown_logical = unknown_logical + $ul, unknown_allocated = unknown_allocated + $ua, failed = failed + $f WHERE dir = $d");
            IndexBuilder.AddParameters(update, "$d", "$l", "$a", "$ul", "$ua", "$f");
            ulong d = start;
            for (int depth = 0; ; depth++)
            {
                if (depth > MaxDepth)
                {
                    throw new InvalidDataException("The directory chain is longer than the limit; the stored tree has a cycle.");
                }

                IndexReader.SetTotals(update, d, delta);
                if (update.ExecuteNonQuery() != 1)
                {
                    if (d == start)
                    {
                        throw new InvalidDataException($"Directory {d:X16} has no totals row; the stored tree is broken.");
                    }

                    // The chain reaches a directory that was deleted while a move out of it is
                    // still pending: this subtree is an orphan until that resolves, and counts
                    // nowhere above here (the pending marker keeps the gap visible).
                    Orphaned++;
                    return;
                }

                TotalsUpdated++;
                if (d == root || ParentOf(d) is not ulong p)
                {
                    return;
                }

                d = p;
            }
        }

        public long Evicted { get; private set; }

        /// <summary>
        /// A name now belongs to <paramref name="reference"/>, but the index still has it for
        /// another identity: that identity was renamed, moved or deleted, and its state has not
        /// been applied yet. Its stale entry is removed with its contribution, and it becomes
        /// pending, so it is re-read and its directory shows incomplete until then.
        /// </summary>
        private void EvictStaleHolder(ulong reference, Link link)
        {
            using SqliteCommand c = Command("SELECT ref FROM entries WHERE parent = $p AND name = $n");
            c.Parameters.AddWithValue("$p", FileReferences.ToStored(link.Parent));
            c.Parameters.AddWithValue("$n", link.Name);
            if (c.ExecuteScalar() is not long holderStored || FileReferences.FromStored(holderStored) == reference)
            {
                return;
            }

            ulong holder = FileReferences.FromStored(holderStored);
            StoredObject? obj = LoadObject(holder);
            Totals leaving = obj is null ? new Totals(0, 0, 1, 1, 0)
                : obj.Kind == EntryKind.Directory ? IndexReader.ReadTotals(db, tx, holder) ?? Totals.Zero
                : Totals.OfEntry(obj.Kind, obj.Logical, obj.Allocated);
            Propagate(link.Parent, Totals.Zero - leaving);
            using (SqliteCommand d = Command("DELETE FROM entries WHERE parent = $p AND name = $n"))
            {
                d.Parameters.AddWithValue("$p", FileReferences.ToStored(link.Parent));
                d.Parameters.AddWithValue("$n", link.Name);
                d.ExecuteNonQuery();
            }

            AddPending(new PendingFailure(holder, link.Parent, "its name was taken by another identity before its own change was applied", DateTime.UtcNow));
            Evicted++;
        }

        /// <summary>What is already stored directly under <paramref name="directory"/>: entries, child directories' totals and pending markers.</summary>
        private Totals ChildrenTotals(ulong directory)
        {
            Totals sum = Totals.Zero;
            using (SqliteCommand c = Command(
                "SELECT o.kind, o.logical_size, o.allocated, t.logical_total, t.allocated_total, t.unknown_logical, t.unknown_allocated, t.failed " +
                "FROM entries e LEFT JOIN objects o ON o.ref = e.ref LEFT JOIN totals t ON t.dir = e.ref WHERE e.parent = $p"))
            {
                c.Parameters.AddWithValue("$p", FileReferences.ToStored(directory));
                using SqliteDataReader r = c.ExecuteReader();
                while (r.Read())
                {
                    if (r.IsDBNull(0))
                    {
                        sum += new Totals(0, 0, 1, 1, 0);
                    }
                    else if ((EntryKind)r.GetInt64(0) == EntryKind.Directory)
                    {
                        sum += r.IsDBNull(3) ? Totals.Zero : new Totals(r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7));
                    }
                    else
                    {
                        sum += Totals.OfEntry((EntryKind)r.GetInt64(0), r.IsDBNull(1) ? null : r.GetInt64(1), r.IsDBNull(2) ? null : r.GetInt64(2));
                    }
                }
            }

            using (SqliteCommand p = Command("SELECT COUNT(*) FROM pending WHERE parent = $p"))
            {
                p.Parameters.AddWithValue("$p", FileReferences.ToStored(directory));
                long n = (long)p.ExecuteScalar()!;
                for (long i = 0; i < n; i++)
                {
                    sum += IndexReader.PendingMarker;
                }
            }

            using (SqliteCommand f = Command("SELECT COUNT(*) FROM failed_directories WHERE dir = $p"))
            {
                f.Parameters.AddWithValue("$p", FileReferences.ToStored(directory));
                sum += new Totals(0, 0, 0, 0, (long)f.ExecuteScalar()!);
            }

            return sum;
        }

        private ulong? ParentOf(ulong directory)
        {
            using SqliteCommand c = Command("SELECT parent FROM entries WHERE ref = $r");
            c.Parameters.AddWithValue("$r", FileReferences.ToStored(directory));
            object? v = c.ExecuteScalar();
            return v is long p ? FileReferences.FromStored(p) : null;
        }

        private List<Link> LoadLinks(ulong reference)
        {
            using SqliteCommand c = Command("SELECT parent, name FROM entries WHERE ref = $r");
            c.Parameters.AddWithValue("$r", FileReferences.ToStored(reference));
            using SqliteDataReader r = c.ExecuteReader();
            var links = new List<Link>();
            while (r.Read())
            {
                links.Add(new Link(FileReferences.FromStored(r.GetInt64(0)), r.GetString(1)));
            }

            return links;
        }

        private void ReplaceLinks(ulong reference, IReadOnlyList<Link> links)
        {
            using (SqliteCommand d = Command("DELETE FROM entries WHERE ref = $r"))
            {
                d.Parameters.AddWithValue("$r", FileReferences.ToStored(reference));
                d.ExecuteNonQuery();
            }

            using SqliteCommand i = Command("INSERT INTO entries (parent, ref, name) VALUES ($p, $r, $n)");
            IndexBuilder.AddParameters(i, "$p", "$r", "$n");
            foreach (Link l in links.Distinct())
            {
                EvictStaleHolder(reference, l);
                i.Parameters["$p"].Value = FileReferences.ToStored(l.Parent);
                i.Parameters["$r"].Value = FileReferences.ToStored(reference);
                i.Parameters["$n"].Value = l.Name;
                i.ExecuteNonQuery();
            }
        }

        private void UpsertObject(CurrentState s)
        {
            using SqliteCommand c = Command(
                "INSERT INTO objects (ref, kind, attributes, reparse_tag, logical_size, allocated) VALUES ($r, $k, $at, $t, $s, $a) " +
                "ON CONFLICT (ref) DO UPDATE SET kind = excluded.kind, attributes = excluded.attributes, reparse_tag = excluded.reparse_tag, " +
                "logical_size = excluded.logical_size, allocated = excluded.allocated");
            c.Parameters.AddWithValue("$r", FileReferences.ToStored(s.Reference));
            c.Parameters.AddWithValue("$k", (long)s.Kind);
            c.Parameters.AddWithValue("$at", (long)s.Attributes);
            c.Parameters.AddWithValue("$t", (long)s.ReparseTag);
            c.Parameters.AddWithValue("$s", s.Logical is long l ? l : DBNull.Value);
            c.Parameters.AddWithValue("$a", s.Allocated is long a ? a : DBNull.Value);
            c.ExecuteNonQuery();
        }

        private SqliteCommand Command(string sql)
        {
            SqliteCommand c = db.CreateCommand();
            c.Transaction = tx;
#pragma warning disable CA2100 // Every caller passes a constant.
            c.CommandText = sql;
#pragma warning restore CA2100
            return c;
        }
    }
}
