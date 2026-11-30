// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using FolderSize.Indexing;
using Microsoft.Data.Sqlite;

namespace FolderSize.Storage;

/// <summary>Outcome of comparing stored totals with a recomputation from the stored rows.</summary>
/// <param name="Directories">Directories in the recomputation.</param>
/// <param name="Mismatches">Directories whose stored totals differ.</param>
/// <param name="MissingRows">Directories with no stored totals row.</param>
/// <param name="ExtraRows">Stored totals rows for something that is not a directory of the tree.</param>
/// <param name="InvalidRows">Stored rows with a negative component.</param>
public readonly record struct VerifyResult(long Directories, long Mismatches, long MissingRows, long ExtraRows, long InvalidRows)
{
    /// <summary>True when every stored total equals its recomputation.</summary>
    public bool IsConsistent => Mismatches == 0 && MissingRows == 0 && ExtraRows == 0 && InvalidRows == 0;
}

/// <summary>Reads, recomputes and writes totals for one open index database.</summary>
internal static class IndexReader
{
    /// <summary>What one unresolved identity adds to the directory the journal named for it: one unknown contribution.</summary>
    public static readonly Totals PendingMarker = new(0, 0, 1, 1, 0);

    /// <summary>The root reference recorded in the database.</summary>
    public static ulong Root(SqliteConnection db) =>
        FileReferences.FromStored(long.Parse(Sqlite.GetMeta(db, Schema.Keys.RootRef) ?? throw new InvalidOperationException("No root recorded."), CultureInfo.InvariantCulture));

    /// <summary>Rows in a table (constant name only).</summary>
    public static long Count(SqliteConnection db, string table)
    {
        using SqliteCommand command = db.CreateCommand();
#pragma warning disable CA2100 // The table name is a constant chosen by the caller in this assembly.
        command.CommandText = "SELECT COUNT(*) FROM " + table;
#pragma warning restore CA2100
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>Recomputes every directory's totals from the stored entries, objects and failures.</summary>
    public static (Dictionary<ulong, Totals> Totals, List<ulong> Orphans, long Unattached) ComputeTotals(SqliteConnection db, ulong root)
    {
        var calculator = new TotalsCalculator();
        using (SqliteCommand command = db.CreateCommand())
        {
            command.CommandText = "SELECT e.parent, e.ref, o.kind, o.logical_size, o.allocated FROM entries e LEFT JOIN objects o ON o.ref = e.ref";
            using SqliteDataReader r = command.ExecuteReader();
            while (r.Read())
            {
                ulong parent = FileReferences.FromStored(r.GetInt64(0));
                ulong reference = FileReferences.FromStored(r.GetInt64(1));
                if (r.IsDBNull(2))
                {
                    // An entry without an object: its contribution is unknown, not zero.
                    calculator.AddContribution(parent, new Totals(0, 0, 1, 1, 0));
                    continue;
                }

                var kind = (EntryKind)r.GetInt64(2);
                if (kind == EntryKind.Directory)
                {
                    calculator.AddDirectory(reference, parent);
                }
                else
                {
                    long? logical = r.IsDBNull(3) ? null : r.GetInt64(3);
                    long? allocated = r.IsDBNull(4) ? null : r.GetInt64(4);
                    calculator.AddContribution(parent, Totals.OfEntry(kind, logical, allocated));
                }
            }
        }

        using (SqliteCommand pending = db.CreateCommand())
        {
            pending.CommandText = "SELECT parent FROM pending";
            using SqliteDataReader r = pending.ExecuteReader();
            while (r.Read())
            {
                calculator.AddContribution(FileReferences.FromStored(r.GetInt64(0)), PendingMarker);
            }
        }

        using (SqliteCommand failed = db.CreateCommand())
        {
            failed.CommandText = "SELECT dir FROM failed_directories";
            using SqliteDataReader r = failed.ExecuteReader();
            while (r.Read())
            {
                calculator.AddContribution(FileReferences.FromStored(r.GetInt64(0)), new Totals(0, 0, 0, 0, 1));
            }
        }

        (Dictionary<ulong, Totals> totals, List<ulong> orphans) = calculator.Compute(root);
        return (totals, orphans, calculator.UnattachedEntries);
    }

    /// <summary>Replaces the whole totals table.</summary>
    public static void WriteTotals(SqliteConnection db, SqliteTransaction tx, Dictionary<ulong, Totals> totals)
    {
        using (SqliteCommand clear = db.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = "DELETE FROM totals";
            clear.ExecuteNonQuery();
        }

        using SqliteCommand insert = db.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = "INSERT INTO totals (dir, logical_total, allocated_total, unknown_logical, unknown_allocated, failed) VALUES ($d, $l, $a, $ul, $ua, $f)";
        IndexBuilder.AddParameters(insert, "$d", "$l", "$a", "$ul", "$ua", "$f");
        foreach ((ulong dir, Totals t) in totals)
        {
            SetTotals(insert, dir, t);
            insert.ExecuteNonQuery();
        }
    }

    /// <summary>Fills the parameters $d, $l, $a, $ul, $ua and $f.</summary>
    public static void SetTotals(SqliteCommand command, ulong dir, Totals t)
    {
        command.Parameters["$d"].Value = FileReferences.ToStored(dir);
        command.Parameters["$l"].Value = t.Logical;
        command.Parameters["$a"].Value = t.Allocated;
        command.Parameters["$ul"].Value = t.UnknownLogical;
        command.Parameters["$ua"].Value = t.UnknownAllocated;
        command.Parameters["$f"].Value = t.Failed;
    }

    /// <summary>Reads one directory's stored totals, or null.</summary>
    public static Totals? ReadTotals(SqliteConnection db, SqliteTransaction? tx, ulong dir)
    {
        using SqliteCommand command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT logical_total, allocated_total, unknown_logical, unknown_allocated, failed FROM totals WHERE dir = $d";
        command.Parameters.AddWithValue("$d", FileReferences.ToStored(dir));
        using SqliteDataReader r = command.ExecuteReader();
        return r.Read() ? new Totals(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4)) : null;
    }

    /// <summary>
    /// The invariant of the index: every stored total equals the recomputation from the
    /// stored rows, and every directory of the tree has exactly one totals row.
    /// </summary>
    public static VerifyResult Verify(SqliteConnection db)
    {
        (Dictionary<ulong, Totals> expected, List<ulong> _, long _) = ComputeTotals(db, Root(db));
        long mismatches = 0;
        long extra = 0;
        long invalid = 0;
        var seen = new HashSet<ulong>();
        using (SqliteCommand command = db.CreateCommand())
        {
            command.CommandText = "SELECT dir, logical_total, allocated_total, unknown_logical, unknown_allocated, failed FROM totals";
            using SqliteDataReader r = command.ExecuteReader();
            while (r.Read())
            {
                ulong dir = FileReferences.FromStored(r.GetInt64(0));
                var stored = new Totals(r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5));
                seen.Add(dir);
                if (!stored.IsValid)
                {
                    invalid++;
                }

                if (!expected.TryGetValue(dir, out Totals e))
                {
                    extra++;
                }
                else if (e != stored)
                {
                    mismatches++;
                }
            }
        }

        long missing = 0;
        foreach (ulong dir in expected.Keys)
        {
            if (!seen.Contains(dir))
            {
                missing++;
            }
        }

        return new VerifyResult(expected.Count, mismatches, missing, extra, invalid);
    }
}
