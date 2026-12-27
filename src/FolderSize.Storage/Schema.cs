// SPDX-License-Identifier: GPL-3.0-or-later

namespace FolderSize.Storage;

/// <summary>
/// Schema of a per-volume index database (SPEC §4, logical schema), correctness-first:
/// every directory entry keeps its name. No paths, timestamps or extensions are stored.
/// </summary>
internal static class Schema
{
    /// <summary>Version of the tables below. A database with another version is rebuilt, never migrated in place.</summary>
    public const int Version = 3;

    /// <summary>Version of the accounting rules (SPEC §6 as implemented by <c>AccountingRules</c>).</summary>
    public const int AccountingVersion = 1;

    // objects: one row per file or directory identity.
    //   ref           64-bit file reference, stored with FileReferences.ToStored.
    //   kind          FolderSize.Indexing.EntryKind.
    //   logical_size  bytes of the unnamed data stream; NULL = unknown, never 0 for unknown.
    //   allocated     allocation of the unnamed data stream; NULL = unknown.
    // entries: one row per directory entry (a hard link is one row per name, so a file
    //   can have several rows in one parent). Directories have exactly one entry.
    // totals: one row per directory, the root included, over everything below it:
    //   logical_low, logical_high / allocated_low, allocated_high  sum of the known
    //     contributions, as high * 2^62 + low with 0 <= low < 2^62 (schema 3). One 64-bit
    //     column could overflow (see Totals); the low halves of two sums always add in 64 bits;
    //   unknown_logical / unknown_allocated  how many contributions are unknown;
    //   failed  how many directories could not be read completely, itself included.
    //   A logical total is complete when unknown_logical = 0 and failed = 0. Counts, not
    //   flags, so an update can make a total complete again without a rescan.
    // pending (schema 2): identities the journal named whose re-query failed. Each row adds
    //   one unknown contribution to `parent` (and its ancestors) until it is resolved, so no
    //   total that might be wrong is shown as complete. next_attempt is a UTC tick count.
    // meta: volume identity, versions, checkpoint and status, as text key/value pairs. The
    //   checkpoint is the next USN to read from the journal named by journal_id.
    public const string Create = """
        PRAGMA journal_mode = WAL;
        CREATE TABLE meta (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        ) STRICT;
        CREATE TABLE objects (
            ref          INTEGER PRIMARY KEY,
            kind         INTEGER NOT NULL,
            attributes   INTEGER NOT NULL,
            reparse_tag  INTEGER NOT NULL,
            logical_size INTEGER,
            allocated    INTEGER,
            CHECK (logical_size IS NULL OR logical_size >= 0),
            CHECK (allocated IS NULL OR allocated >= 0)
        ) STRICT;
        CREATE TABLE entries (
            parent INTEGER NOT NULL,
            ref    INTEGER NOT NULL,
            name   TEXT NOT NULL,
            PRIMARY KEY (parent, name)
        ) STRICT, WITHOUT ROWID;
        CREATE TABLE totals (
            dir               INTEGER PRIMARY KEY,
            logical_low       INTEGER NOT NULL CHECK (logical_low >= 0),
            logical_high      INTEGER NOT NULL CHECK (logical_high >= 0),
            allocated_low     INTEGER NOT NULL CHECK (allocated_low >= 0),
            allocated_high    INTEGER NOT NULL CHECK (allocated_high >= 0),
            unknown_logical   INTEGER NOT NULL CHECK (unknown_logical >= 0),
            unknown_allocated INTEGER NOT NULL CHECK (unknown_allocated >= 0),
            failed            INTEGER NOT NULL CHECK (failed >= 0)
        ) STRICT;
        CREATE TABLE failed_directories (
            dir   INTEGER PRIMARY KEY,
            error INTEGER NOT NULL
        ) STRICT;
        CREATE TABLE pending (
            ref           INTEGER PRIMARY KEY,
            parent        INTEGER NOT NULL,
            attempts      INTEGER NOT NULL CHECK (attempts >= 1),
            next_attempt  INTEGER NOT NULL,
            last_error    TEXT NOT NULL
        ) STRICT;
        """;

    /// <summary>Indexes created after the bulk load, so the load does not maintain them row by row.</summary>
    public const string CreateIndexes = """
        CREATE INDEX entries_by_ref ON entries (ref);
        """;

    /// <summary>Meta keys.</summary>
    public static class Keys
    {
        public const string SchemaVersion = "schema_version";
        public const string AccountingVersion = "accounting_version";
        public const string VolumeSerial = "volume_serial";
        public const string RootRef = "root_ref";
        public const string Generation = "generation";
        public const string Status = "status";
        public const string Checkpoint = "checkpoint";
        public const string Provider = "provider";
        public const string BuiltUtc = "built_utc";
        public const string JournalId = "journal_id";
    }

    /// <summary>Values of <see cref="Keys.Status"/>.</summary>
    public static class Status
    {
        /// <summary>Being built; never opened as an index.</summary>
        public const string Staging = "staging";

        /// <summary>Built and validated; may be published.</summary>
        public const string Ready = "ready";
    }
}
