# Phase 1 core model and storage: notes

What was built for Phase 1 (SPEC §14), what was tested and how to reproduce it. Evidence labels as in the decision records: **[D]** documented by the vendor, **[I]** seen in an existing implementation, **[M]** measured in this project, **[A]** assumption, **[P]** needs a proof of concept.

Unit and crash tests ran non-elevated in the Hyper-V guest. They need no elevation and touch only a temporary directory, so they can also run on the host. The fixture, mutation and benchmark runs used the synthetic VHDX volumes in the guest (`docs/dev-environment.md`) and the file layout provider, the primary provider under ADR-001.

## Dependencies

`Microsoft.Data.Sqlite` 10.0.15 (MIT) is the one direct package. It brings in SQLitePCLRaw 2.1.13 (Apache-2.0), whose native `e_sqlite3.dll` contains SQLite 3.53.x (public domain). All are pinned by lock files. The licence checks and their one provenance gap (no `v2.1.13` tag upstream) are recorded in `THIRD-PARTY-NOTICES.md`.

## Identity (brief step 2)

- **Key.** The index key is the 64-bit NTFS file reference, a 48-bit record number plus a 16-bit sequence number. It is stored in SQLite as the signed integer with the same 64 bits, which is lossless both ways; references with the top bit set are stored as negative numbers. Unit tests cover 0, the root, the signed boundary and all-ones [M].
- **128-bit identifiers** from the directory provider are accepted only when their high 64 bits are zero. Otherwise they are rejected, never truncated. That matches what Phase 0B measured on NTFS [M].
- **Reused records.** A record number reused for another file has a different sequence number, so it is a different key. The file layout re-query, filtered on the full reference, does not return the old identity, so the update treats it as deleted. This is consistent with the mutation test, where deleted files came back as not returned [M]; it was not tested with a deliberately reused record [P].

## Schema v1 (brief step 3)

`src/FolderSize.Storage/Schema.cs`:

| Table | Rows | Notes |
|---|---|---|
| `meta` | key/value | Schema and accounting version, volume serial, root reference, generation, status (`staging` or `ready`), checkpoint, provider, build time |
| `objects` | one per identity | Kind (accounting class), attributes, reparse tag, logical size and allocation; **NULL means unknown**, never 0 |
| `entries` | one per directory entry | `(parent, name)` primary key, index on `ref`; every name is kept, including several names of one file in one directory |
| `totals` | one per directory | Known logical and allocated bytes, counts of unknown contributions, and failed directories below |
| `failed_directories` | one per failure | Directory and Win32 error, from the provider |

- **Why counts.** Totals carry counts of unknowns and failures rather than a complete flag, so an update can make a total complete again without a rescan.
- **What is not stored.** Paths, timestamps and extensions.

## Build, publish and clean-up (step 4)

- **Load.** `IndexBuilder` is a provider sink. It inserts objects and entries in transactions of 50,000 records with prepared statements, then builds the secondary index.
- **Stale sizes.** If two entries of one identity report different sizes (stale directory-entry copies, step 7 of Phase 0B), the size becomes unknown, not either value.
- **Totals.** Computed once, in memory, from the leaves upward (`TotalsCalculator`), with checked arithmetic. A directory reached twice is an error; orphans and unattached entries are counted.
- **Ready.** The database is marked `ready` only after the stored totals verify against a recomputation from the stored rows.
- **Generations.** `IndexDirectory` keeps numbered generations, `<key>.g000001.db`, and a pointer file, `<key>.current`.
  - A database file is never renamed.
  - Publishing checks the generation is a ready index of this schema, checkpoints its WAL into the main file, then replaces the pointer with one write-through temporary file and one rename.
  - `CleanUp` deletes every other generation, as left by a crash during a build.

## State-based update (step 5)

`IndexStore.Apply(states, checkpoint)` takes the current state of a set of identities and applies them in **one transaction**:
- each state is a file or directory with all of its names, or a confirmed deletion;
- objects, entries and every affected ancestor total are updated, and the checkpoint is stored.

Rules:
- **Order.** Directories that exist are applied first, parents before children, so a new directory and its new contents can arrive in one batch. Then all non-directories. Then deleted directories, deepest first.
- **Files.** A file's old contribution leaves every old parent and its ancestors, and its new contribution joins every new parent. That covers resizes, added and removed names, and moves between directories.
- **Directory moves.** A moved directory carries its whole subtree's totals from the old ancestors to the new ones. A move under its own descendant is rejected.
- **Failure.** Any inconsistency, such as a directory with two names, a missing totals row or a total that would go negative (a `CHECK` constraint), aborts the transaction, and nothing in the batch is applied.
- **Idempotence.** Applying the same states twice changes nothing; this is tested.
- **Reading state.** `CurrentState.Read` turns a file layout re-query into states. A requested identity that is not returned is a confirmed deletion. A failing query throws, and nothing is applied, so a transient failure is never mistaken for a deletion.

## Correctness tests (step 6)

Run: `out\dotnet\bin\FolderSize.Storage.Tests\release_win-x64\FolderSize.Storage.Tests.exe`, non-elevated.

- **18 tests pass** [M]:
  - identity encoding, contribution rules and checked arithmetic;
  - orphan and non-tree detection;
  - hard links in one directory and across directories;
  - conflicting sizes stored as unknown;
  - a failed directory incomplete up the tree but not in its sibling;
  - publishing, clean-up and refusing an unfinished staging database;
  - idempotence, rollback of a broken batch, and refusing a move under a descendant;
  - a model test of **600 random updates**, checked every 50 steps against an independent in-memory model of the tree. The updates were file creates, resizes (some to unknown), hard links added and removed, file and directory moves, empty-directory deletes, and a new directory with a new file in one batch.
- **Three deliberate bugs, all caught.** Each was introduced into the update code and then reverted, and the model and crash tests failed for every one [M]:
  - the old contribution not removed;
  - a moved directory not leaving its old ancestors;
  - propagation stopping at the first ancestor.
- **Fixture:** `index-build --root R:\` then `index-compare --subtree fx --expected out\fixture\expected.json`. 24 of 24 directories equal their known totals, all complete; the invariant holds over 30 directories [M].
- **Mutation test on real NTFS:** `index-mutate --root R:\ --scratch R:\mut` [M].
  - **Changes (14 steps):** create directories, create, append to and truncate files, add a hard link in another directory and one in the same directory, write through the second name, remove a name, move a file across directories, move a directory with contents, delete a file with two names, and delete directories.
  - **Method:** after each step only the touched identities were re-queried and applied.
  - **Result:** every stored total equalled a fresh full build of the volume, and the invariant held, at every step.

## Crash and recovery (step 7)

`FolderSize.Storage.Tests.exe Killed --kills 200`: a child copy of the test program works in a loop and is killed with `TerminateProcess` at a random moment after it reports ready. The parent then opens the published index with no repair step. Results [M]:

| Run | Kills | Outcome |
|---|---|---|
| Updates (`Apply` in a loop, checkpoint = step number) | 200 | After every kill, the index matched the model after exactly the number of updates its checkpoint records, and its invariant held. 187 kills followed new progress; the final checkpoint was 8,161 |
| Builds and publishes (new generation, publish, repeat) | 200 | After every kill and clean-up, the pointer named a complete, ready generation equal to the model it was built from. 160 different generations were found published; no other generation files remained |

- **Process crash: atomic.** These runs show updates and publishes are atomic under a crash of the process.
- **Power loss: not proven.** A killed process leaves the operating system's cache intact.
- **What the code does for power loss.** The databases use `synchronous = FULL` [D, SQLite flushes the WAL on every commit in this mode]. The pointer is written through and flushed before the rename, but the rename itself is not flushed (it uses no `MOVEFILE_WRITE_THROUGH`).
- **Not tested [P]:** power loss or a VM reset in the middle of a commit, a full disk, and a database corrupted on disk.

## Measurements (step 8)

Full results are in `docs/benchmarks/2026-11-29-phase1-index-vm/`. Whole 1,040,204-entry benchmark volume, warm, medians of five builds, VM [M]:
- **Whole build: 8.40 s.** Enumeration and load 6.31 s, secondary index 0.55 s, totals 0.81 s, verification 0.66 s, publish 14 ms.
- **Size and memory.** The database is 98.8 MB with all (short) names; the WAL peaked at 6.6 MB; peak working set was 184 MB.
- **Against §12.** Every planning target is met in this guest. The size figure depends on name length, and the benchmark names are short.

## Open points

- **Omitting file names.** Not measured yet (§4); the size with names is below.
- **Durability setting.** `synchronous = FULL` was chosen for durability; its cost against `NORMAL` was not measured.
- **Readers.** Phase 1 has no readers. A published generation is replaced only through the pointer file; once the service has readers (Phase 3), it must close old-generation connections before clean-up can delete them. `CleanUp` already skips files in use.
- **Corner cases left for Phase 2.** Removing a directory that still has entries leaves those entries as orphans; they are counted, not resolved. An identity that changes between file and directory under one reference is handled as a delete then a create; it cannot happen on NTFS while the sequence number is part of the key [A].
