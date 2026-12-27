# ADR-004: SQLite WAL, per-volume databases, materialized folder totals

**Status:** Proposed (direction agreed; schema v1, publish mechanism and state-based update built and tested in Phase 1)  
**Last updated:** 2026-12-27  
**Specification:** docs/spec/storage.md (§4)  
**Research notes:** docs/research/storage-notes.md · **Raw results:** docs/benchmarks/2026-11-29-phase1-index-vm/

Evidence labels: **[D]** documented by the vendor, **[I]** seen in an existing implementation, **[M]** measured in this project, **[A]** assumption, **[E]** estimate, **[P]** needs a proof of concept.

## Context

The service keeps a durable index per volume: identities, directory entries and precomputed folder totals. It is built from a provider run (ADR-001, option A: the file layout provider), updated from re-queried file state (ADR-005), and read by a query engine that Explorer reaches only through the service (ADR-007). The index is disposable: NTFS is authoritative, and any doubt triggers a rebuild (SPEC §4).

## Constraints

- **Identity.** Lossless file identities. A volume identity that does not depend on the drive letter.
- **Correctness.** Unknown is never zero; integer bytes with checked arithmetic.
- **Writes.** One writer per volume. Object, entry, total and checkpoint changes are applied in one transaction.
- **Publish.** An unpublished staging generation, and an atomic publish.
- **Privacy.** No paths, timestamps or extensions stored.
- **Dependencies.** GPL-3.0-compatible packages only, pinned (ADR-011).

## Alternatives considered

| Alternative | Status | Reason |
|---|---|---|
| SQLite (`Microsoft.Data.Sqlite`, WAL), one database per volume | **Built** | Transactions, WAL readers, single-file storage, a maintained .NET provider [D]. Licences verified (`THIRD-PARTY-NOTICES.md`) |
| A custom file format | Not pursued | Crash safety and transactions would have to be built and proven from scratch |
| One database for all volumes | Not pursued | Couples volumes' rebuilds, locks and lifetimes, against SPEC §4 |
| Publish by renaming the staging database over the published one | Rejected | SPEC §4 forbids renaming a live SQLite database apart from its `-wal` and `-shm` files |

## Decision / recommendation

**No decision is taken here.** Recommendation: adopt the Phase 1 design as built.

1. **Identity.** The 64-bit NTFS file reference, stored as the signed integer with the same bits. 128-bit identifiers are accepted only when their high 64 bits are zero [M].
2. **Schema v1, correctness-first.** `objects`, `entries` (every name), `totals` and `failed_directories`, plus `meta`.
   - Unknown sizes are NULL.
   - Totals carry known bytes plus counts of unknown contributions and failed directories, so completeness can be restored incrementally.
3. **Generations.** Numbered generation files and a pointer file replaced with one rename. Clean-up deletes every unpublished generation.
4. **Settings.** WAL with `synchronous = FULL`, pooling off, prepared statements, 50,000-record load transactions, and the secondary index built after the load.
5. **Updates.** State-based updates in one transaction per batch, idempotent, and aborted whole on any inconsistency.

Volume identity is recorded as the volume serial only in Phase 1. A persistent volume GUID key, and checks for cloned, reformatted or reconnected volumes, are still to do [P].

### Schema v2 (Phase 2, 2026-11-29)

Schema version 2 adds a `pending` table and a `journal_id` meta key, and the checkpoint is now the journal cursor. A version 1 database is rebuilt, not migrated, as the schema rules require.

- Each pending row adds one unknown contribution to the directory it names. Totals stay consistent and show incomplete until the identity is re-read.
- `Verify` includes the pending markers.
- The update path also handles states that arrive out of order: deferral, eviction of a stale name holder, adoption of children by a late directory, and propagation that stops at orphans. Each is described in `docs/research/journal-notes.md` [M].

### Schema v3 (2026-12-27)

Byte totals are exact 128-bit sums, each stored in two columns (`high * 2^62 + low`). Versions 1 and 2 are rebuilt, not migrated.

- **Why.** A sparse file can claim an enormous size at almost no cost, and counts once per hard link, so any user could push a 64-bit total past its range. That raised an error and stopped the volume's build or updates.
- **Behaviour now.** A total above the largest 64-bit size is reported as unknown (`Totals.LogicalComplete`, `LogicalSize`), and only for the directories above the files that cause it. Everything else stays exact.
- **Why not cap the total.** Updates subtract what leaves a directory. From a capped total that would leave a wrong size behind.
- **Evidence** [M]: builds, moves, deletes and random updates with sizes near the 64-bit limit match the model. Not tried with real sparse files on NTFS.
- The harness's own `FolderTotalsSink` still stops on overflow. The service does not use it.

## Trade-offs

- **All names stored.** That costs space: 98.8 MB for 1.04 million short names [M]. Omitting file names (§4) could shrink it, but is not measured, and complete link-set reconciliation still needs a names-equivalent.
- **Durability against power loss.** `synchronous = FULL` costs write latency on every commit; it was chosen for durability, and its cost against `NORMAL` was not measured.
- **Pointer file.** It adds one small file per volume, but never renames a database.

## Evidence and exact environment

- **Environment.** Hyper-V guest, Windows 11 26H2 build 26300.9457, x64. SQLite 3.53.x through `Microsoft.Data.Sqlite` 10.0.15. The volumes are synthetic VHDX fixtures (`docs/dev-environment.md`).
- **Unit and model tests: 18 pass** [M]. They include 600 random updates checked against an independent model, and idempotence and rollback tests. Three deliberate bugs in the update code were each caught and then reverted.
- **Fixture.** The index built from `R:\` matches all 24 known totals of `fx`, and its invariant holds [M].
- **Mutation test on real NTFS.** 14 steps covering hard links (same and different directories), moves of files and directories, truncation and deletes. After every step, every stored total equals a fresh full build [M].
- **Crash tests.** 200 kills during updates and 200 during builds and publishes. After every kill, the published index was exactly the old or new state, matching the model at its checkpoint, with the invariant holding [M]. These runs establish atomicity under a process crash only. Power loss is **not tested**.
- **Size and speed.** 1,040,204 entries: build and publish 8.40 s, database 98.8 MB, WAL peak 6.6 MB, peak working set 184 MB. Medians of five warm runs in the VM [M].

## Known limitations

- **Power loss.** Not tested. The pointer rename is not flushed with `MOVEFILE_WRITE_THROUGH`.
- **Scale and hardware.** Only one database size was measured, with short names. Nothing at 5 to 10 million objects, and nothing on physical disks.
- **Not built yet.** Volume GUID identity and reconnection checks; WAL and free-space monitoring.
- **Readers.** The reader and writer design for the service is not built.
- **Orphans.** Deleting a directory that still has entries leaves them counted as orphans, not resolved.

## Compatibility, security and licensing impact

- **Licensing.** Microsoft.Data.Sqlite (MIT) and SQLitePCLRaw (Apache-2.0) with SQLite (public domain), all GPL-3.0-compatible. One provenance gap is recorded: there is no upstream tag for SQLitePCLRaw 2.1.13.
- **Security.** The database holds every directory and file name on the volume, so the ACL-protected location of SPEC §4 is required before real data is indexed outside tests. Phase 1 used test directories only.
- **Protected directory (2026-12-27).** `IndexDirectory.OpenProtected` creates the directory for SYSTEM and Administrators only, with inheritance off. It refuses an existing directory that is not already like that, has another owner, contains a reparse point or anything another user owns or can use, or lies under a parent another user could replace. It never repairs one, because its contents may have been planted. The service must use it; the plain constructor is for tests and the harness. The parent must exist, so `%ProgramData%\FolderSize` and `Indexes` are each created this way in turn. The checks pass on an elevated Windows runner in GitHub Actions, commit `94581dd` [M]; not tried with a second real user or as SYSTEM.

## Acceptance gates

1. **Fixture totals reproduced from a stored index:** met [M].
2. **Updates equal a fresh build after every change, on real NTFS and in the model:** met [M].
3. **Atomic under process crash for updates and publishes:** met, 400 kills [M].
4. **Durable under power loss:** **not run**.
5. **§12 size and time targets:** met in a VM for 1.04 million short-named objects [M]. Not run at scale or on reference hardware.
6. **Volume identity robust to drive-letter changes and cloning:** **not built**.

## Rollback or revisit conditions

- If power-loss testing shows lost or torn commits, revisit the durability settings and the pointer write.
- If database size on real volumes exceeds 250 MB per million objects, evaluate omitting file names.
- If the update path cannot keep up with journal churn in Phase 2, revisit the batch and transaction design.
