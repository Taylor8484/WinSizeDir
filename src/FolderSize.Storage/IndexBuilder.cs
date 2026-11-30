// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using FolderSize.Indexing;
using Microsoft.Data.Sqlite;

namespace FolderSize.Storage;

/// <summary>Timings and counts of one build.</summary>
/// <param name="Records">Records received from the provider.</param>
/// <param name="Objects">Distinct file and directory identities stored, the root included.</param>
/// <param name="SizeConflicts">Identities whose entries reported different sizes; their size is stored as unknown.</param>
/// <param name="FailedDirectories">Directories the provider could not read completely.</param>
/// <param name="Orphans">Directories not reachable from the root.</param>
/// <param name="UnattachedEntries">Entries whose parent is not a known directory.</param>
/// <param name="LoadMs">Time spent inserting records, as measured inside the sink.</param>
/// <param name="IndexMs">Time to build the secondary index after the load.</param>
/// <param name="TotalsMs">Time to compute and write the totals.</param>
/// <param name="VerifyMs">Time to verify the stored totals, or 0 when not verified.</param>
/// <param name="NameConflicts">Entries skipped because their (directory, name) was already taken: only under churn during the enumeration.</param>
public readonly record struct BuildResult(
    long Records, long Objects, long SizeConflicts, long FailedDirectories, long Orphans, long UnattachedEntries,
    double LoadMs, double IndexMs, double TotalsMs, double VerifyMs, long NameConflicts = 0);

/// <summary>
/// Builds a staging index from one provider run (SPEC §4, §5.4 steps 3 and 6). Records are
/// inserted in batched transactions with prepared statements; totals are computed once,
/// in memory, after the load. The result is marked <see cref="Schema.Status.Ready"/> only
/// after it verified; until then it is a staging database that is never opened as an index.
/// </summary>
public sealed class IndexBuilder : IIndexSink, IDisposable
{
    /// <summary>Records per transaction during the load.</summary>
    public const int BatchSize = 50_000;

    private readonly SqliteConnection _db;
    private readonly SqliteCommand _insertObject;
    private readonly SqliteCommand _conflict;
    private readonly SqliteCommand _insertEntry;
    private readonly Dictionary<ulong, int> _failures = [];
    private readonly Stopwatch _load = new();
    private SqliteTransaction? _transaction;
    private int _inBatch;
    private ulong _root;
    private bool _haveRoot;
    private long _records;
    private long _conflicts;
    private long _nameConflicts;
    private bool _finished;

    /// <summary>Creates a new staging database at <paramref name="path"/>, which must not exist.</summary>
    /// <param name="path">The staging database file.</param>
    /// <param name="provider">Name of the provider, recorded in the database.</param>
    public IndexBuilder(string path, string provider)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (File.Exists(path))
        {
            throw new IOException($"{path} already exists; a staging database is always built new.");
        }

        _db = Sqlite.Open(path, SqliteOpenMode.ReadWriteCreate);
        Sqlite.Execute(_db, Schema.Create);
        Sqlite.SetMeta(_db, Schema.Keys.SchemaVersion, Sqlite.Text(Schema.Version));
        Sqlite.SetMeta(_db, Schema.Keys.AccountingVersion, Sqlite.Text(Schema.AccountingVersion));
        Sqlite.SetMeta(_db, Schema.Keys.Status, Schema.Status.Staging);
        Sqlite.SetMeta(_db, Schema.Keys.Provider, provider);
        Sqlite.SetMeta(_db, Schema.Keys.Checkpoint, "0");

        _insertObject = _db.CreateCommand();
        _insertObject.CommandText = "INSERT OR IGNORE INTO objects (ref, kind, attributes, reparse_tag, logical_size, allocated) VALUES ($ref, $kind, $attr, $tag, $size, $alloc)";
        AddParameters(_insertObject, "$ref", "$kind", "$attr", "$tag", "$size", "$alloc");
        _conflict = _db.CreateCommand();
        _conflict.CommandText = "UPDATE objects SET logical_size = NULL WHERE ref = $ref AND logical_size IS NOT $size";
        AddParameters(_conflict, "$ref", "$size");
        _insertEntry = _db.CreateCommand();
        // Under live churn an enumeration can see one name twice (the old holder before a rename
        // and the new one after). The second is skipped and counted; the reconciliation passes
        // re-read both identities from the journal.
        _insertEntry.CommandText = "INSERT OR IGNORE INTO entries (parent, ref, name) VALUES ($parent, $ref, $name)";
        AddParameters(_insertEntry, "$parent", "$ref", "$name");
    }

    /// <inheritdoc />
    public void OnRoot(FileId128 rootId, ulong volumeSerialNumber)
    {
        _root = FileReferences.FromFileId128(rootId);
        _haveRoot = true;
        Sqlite.SetMeta(_db, Schema.Keys.RootRef, Sqlite.Text(FileReferences.ToStored(_root)));
        Sqlite.SetMeta(_db, Schema.Keys.VolumeSerial, volumeSerialNumber.ToString("X16", CultureInfo.InvariantCulture));
        Sqlite.Execute(_db, "INSERT INTO objects (ref, kind, attributes, reparse_tag, logical_size, allocated) VALUES (" +
            Sqlite.Text(FileReferences.ToStored(_root)) + ", " + Sqlite.Text((long)EntryKind.Directory) + ", 16, 0, 0, 0)");
    }

    /// <inheritdoc />
    public void OnRecord(in FsRecord record)
    {
        _load.Start();
        _transaction ??= _db.BeginTransaction();
        ulong reference = FileReferences.FromFileId128(record.FileId);
        ulong parent = FileReferences.FromFileId128(record.ParentId);
        EntryKind kind = AccountingRules.Classify(record);
        long? size = kind == EntryKind.Directory ? 0 : record.EndOfFile;
        long? allocation = kind == EntryKind.Directory ? 0 : record.AllocationSize;

        _insertObject.Transaction = _transaction;
        _insertObject.Parameters["$ref"].Value = FileReferences.ToStored(reference);
        _insertObject.Parameters["$kind"].Value = (long)kind;
        _insertObject.Parameters["$attr"].Value = (long)record.Attributes;
        _insertObject.Parameters["$tag"].Value = (long)record.ReparseTag;
        _insertObject.Parameters["$size"].Value = size;
        _insertObject.Parameters["$alloc"].Value = allocation;
        if (_insertObject.ExecuteNonQuery() == 0)
        {
            // A second entry of the same file (a hard link). If it reports a different size,
            // one of the copies is stale; the size becomes unknown rather than either value.
            _conflict.Transaction = _transaction;
            _conflict.Parameters["$ref"].Value = FileReferences.ToStored(reference);
            _conflict.Parameters["$size"].Value = size;
            _conflicts += _conflict.ExecuteNonQuery();
        }

        _insertEntry.Transaction = _transaction;
        _insertEntry.Parameters["$parent"].Value = FileReferences.ToStored(parent);
        _insertEntry.Parameters["$ref"].Value = FileReferences.ToStored(reference);
        _insertEntry.Parameters["$name"].Value = new string(record.Name);
        if (_insertEntry.ExecuteNonQuery() == 0)
        {
            _nameConflicts++;
        }

        _records++;
        if (++_inBatch >= BatchSize)
        {
            CommitBatch();
        }

        _load.Stop();
    }

    /// <inheritdoc />
    public void OnDirectoryFailure(FileId128 directoryId, ReadOnlySpan<char> relativePath, int win32Error, string detail) =>
        _failures[FileReferences.FromFileId128(directoryId)] = win32Error;

    /// <summary>
    /// Finishes the load: builds the secondary index, computes and writes every directory's
    /// totals in one transaction, optionally verifies them against a recomputation from the
    /// stored rows, and marks the database ready with the given generation.
    /// </summary>
    /// <param name="generation">Generation number recorded in the database.</param>
    /// <param name="verify">Recompute the totals from the stored rows and compare before marking ready.</param>
    /// <returns>Counts and timings.</returns>
    public BuildResult Finish(long generation, bool verify = true)
    {
        if (!_haveRoot)
        {
            throw new InvalidOperationException("The provider reported no root.");
        }

        CommitBatch();

        var t = Stopwatch.StartNew();
        Sqlite.Execute(_db, Schema.CreateIndexes);
        double indexMs = t.Elapsed.TotalMilliseconds;

        t.Restart();
        using (SqliteTransaction ftx = _db.BeginTransaction())
        {
            using SqliteCommand failed = _db.CreateCommand();
            failed.Transaction = ftx;
            failed.CommandText = "INSERT INTO failed_directories (dir, error) VALUES ($dir, $error)";
            AddParameters(failed, "$dir", "$error");
            foreach ((ulong dir, int error) in _failures)
            {
                failed.Parameters["$dir"].Value = FileReferences.ToStored(dir);
                failed.Parameters["$error"].Value = (long)error;
                failed.ExecuteNonQuery();
            }

            ftx.Commit();
        }

        (Dictionary<ulong, Totals> totals, List<ulong> orphans, long unattached) = IndexReader.ComputeTotals(_db, _root);
        using (SqliteTransaction tx = _db.BeginTransaction())
        {
            IndexReader.WriteTotals(_db, tx, totals);
            Sqlite.SetMeta(_db, Schema.Keys.Generation, Sqlite.Text(generation), tx);
            Sqlite.SetMeta(_db, Schema.Keys.BuiltUtc, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), tx);
            Sqlite.SetMeta(_db, "orphans", Sqlite.Text(orphans.Count), tx);
            Sqlite.SetMeta(_db, "unattached_entries", Sqlite.Text(unattached), tx);
            tx.Commit();
        }

        double totalsMs = t.Elapsed.TotalMilliseconds;

        double verifyMs = 0;
        if (verify)
        {
            t.Restart();
            VerifyResult v = IndexReader.Verify(_db);
            verifyMs = t.Elapsed.TotalMilliseconds;
            if (!v.IsConsistent)
            {
                throw new InvalidDataException($"The staging index failed verification: {v}");
            }
        }

        Sqlite.SetMeta(_db, Schema.Keys.Status, Schema.Status.Ready);
        Sqlite.Execute(_db, "PRAGMA wal_checkpoint(TRUNCATE);");
        long objects = IndexReader.Count(_db, "objects");
        _finished = true;
        return new BuildResult(_records, objects, _conflicts, _failures.Count, orphans.Count, unattached,
            _load.Elapsed.TotalMilliseconds, indexMs, totalsMs, verifyMs, _nameConflicts);
    }

    /// <summary>Closes the database. An unfinished staging database stays marked <see cref="Schema.Status.Staging"/>.</summary>
    public void Dispose()
    {
        if (!_finished)
        {
            _transaction?.Rollback();
        }

        _transaction?.Dispose();
        _insertObject.Dispose();
        _conflict.Dispose();
        _insertEntry.Dispose();
        _db.Dispose();
    }

    internal static void AddParameters(SqliteCommand command, params string[] names)
    {
        foreach (string name in names)
        {
            command.Parameters.Add(new SqliteParameter { ParameterName = name });
        }
    }

    private void CommitBatch()
    {
        _transaction?.Commit();
        _transaction?.Dispose();
        _transaction = null;
        _inBatch = 0;
    }
}
