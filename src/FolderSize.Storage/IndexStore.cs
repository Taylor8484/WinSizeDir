// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FolderSize.Indexing;
using Microsoft.Data.Sqlite;

namespace FolderSize.Storage;

/// <summary>Counts from one <see cref="IndexStore.Apply"/>.</summary>
/// <param name="States">States applied.</param>
/// <param name="TotalsRowsUpdated">Ancestor totals rows changed.</param>
/// <param name="UnattachedLinks">Links whose parent is not a known directory; stored, but they count nowhere.</param>
/// <param name="OrphanedEntries">Entries left under a directory whose deletion was applied.</param>
public readonly record struct ApplyResult(long States, long TotalsRowsUpdated, long UnattachedLinks, long OrphanedEntries);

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

    /// <summary>Applies current states and sets the checkpoint, in one transaction.</summary>
    /// <param name="states">Current states, at most one per reference.</param>
    /// <param name="checkpoint">The checkpoint value to store with them.</param>
    /// <returns>Counts.</returns>
    public ApplyResult Apply(IReadOnlyList<CurrentState> states, long checkpoint)
    {
        ArgumentNullException.ThrowIfNull(states);
        if (states.Select(s => s.Reference).Distinct().Count() != states.Count)
        {
            throw new ArgumentException("More than one state for the same reference.", nameof(states));
        }

        using SqliteTransaction tx = _db.BeginTransaction();
        var run = new Run(_db, tx, Root);

        // Order: directories that exist (parents before children, so a new parent exists
        // before anything is placed in it), then every non-directory, then deleted
        // directories, deepest first, after their contents have been removed.
        var stored = states.ToDictionary(s => s.Reference, s => run.LoadObject(s.Reference));
        var presentDirectories = states.Where(s => s.Exists && s.Kind == EntryKind.Directory).ToList();
        var others = states.Where(s => !(s.Exists && s.Kind == EntryKind.Directory) && !(!s.Exists && stored[s.Reference]?.Kind == EntryKind.Directory)).ToList();
        var deletedDirectories = states.Where(s => !s.Exists && stored[s.Reference]?.Kind == EntryKind.Directory)
            .OrderByDescending(s => run.Depth(s.Reference)).ToList();

        while (presentDirectories.Count > 0)
        {
            int before = presentDirectories.Count;
            presentDirectories.RemoveAll(s =>
            {
                if (s.Links.Count != 1)
                {
                    throw new InvalidDataException($"Directory {s.Reference:X16} has {s.Links.Count} names; a directory has exactly one.");
                }

                if (!run.IsDirectory(s.Links[0].Parent) && presentDirectories.Any(o => o.Reference == s.Links[0].Parent))
                {
                    return false; // Its parent is also in this batch and not applied yet.
                }

                run.ApplyDirectory(s, stored[s.Reference]);
                return true;
            });
            if (presentDirectories.Count == before)
            {
                throw new InvalidDataException("The directories in this batch form a cycle.");
            }
        }

        foreach (CurrentState s in others)
        {
            run.ApplyFile(s, stored[s.Reference]);
        }

        foreach (CurrentState s in deletedDirectories)
        {
            run.DeleteDirectory(s.Reference);
        }

        Sqlite.SetMeta(_db, Schema.Keys.Checkpoint, Sqlite.Text(checkpoint), tx);
        tx.Commit();
        return new ApplyResult(states.Count, run.TotalsUpdated, run.Unattached, run.Orphaned);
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

        public void ApplyDirectory(CurrentState s, StoredObject? old)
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
                UpsertObject(s);
                using SqliteCommand t = Command("INSERT INTO totals (dir, logical_total, allocated_total, unknown_logical, unknown_allocated, failed) VALUES ($r, 0, 0, 0, 0, 0)");
                t.Parameters.AddWithValue("$r", FileReferences.ToStored(s.Reference));
                t.ExecuteNonQuery();
                ReplaceLinks(s.Reference, s.Links);
                return;
            }

            ulong? oldParent = ParentOf(s.Reference);
            UpsertObject(s);
            if (oldParent == link.Parent)
            {
                ReplaceLinks(s.Reference, s.Links); // A rename in place moves no bytes.
                return;
            }

            // A move: the whole subtree's totals leave the old ancestors and join the new ones.
            Totals subtree = IndexReader.ReadTotals(db, tx, s.Reference) ?? Totals.Zero;
            if (oldParent is ulong op)
            {
                Propagate(op, Totals.Zero - subtree);
            }

            for (ulong? a = link.Parent; a is ulong x && x != root; a = ParentOf(x))
            {
                if (x == s.Reference)
                {
                    throw new InvalidDataException($"Moving directory {s.Reference:X16} under its own descendant.");
                }
            }

            ReplaceLinks(s.Reference, s.Links);
            Propagate(link.Parent, subtree);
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

        public void DeleteDirectory(ulong directory)
        {
            Totals subtree = IndexReader.ReadTotals(db, tx, directory) ?? Totals.Zero;
            if (ParentOf(directory) is ulong parent)
            {
                Propagate(parent, Totals.Zero - subtree);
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
                    throw new InvalidDataException($"Directory {d:X16} has no totals row; the stored tree is broken.");
                }

                TotalsUpdated++;
                if (d == root || ParentOf(d) is not ulong p)
                {
                    return;
                }

                d = p;
            }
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
            foreach (Link l in links)
            {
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
