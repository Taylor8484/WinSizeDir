# Phase 2 USN journal reconciliation: notes

What was built for Phase 2 (SPEC §14), what the tests found and how to reproduce them. Evidence labels: **[D]** documented by the vendor, **[I]** seen in an existing implementation, **[M]** measured in this project, **[A]** assumption, **[P]** needs a proof of concept.

Every **[M]** below was measured in the Hyper-V guest on synthetic VHDX volumes, with journals created for testing under the maintainer's decision of 2026-11-29. Raw results are in `docs/benchmarks/2026-11-29-phase2-journal-vm/`.

## What was built

- **`UsnJournal`, `UsnRecordParser`** (`FolderSize.Indexing`).
  - Calls: `FSCTL_QUERY_USN_JOURNAL` and `FSCTL_READ_USN_JOURNAL` on a read-only volume handle; no other journal control code is declared.
  - Parsing: bounds-checked `USN_RECORD_V2`, with only the file reference, parent, USN and reason taken.
  - Errors: not active, being deleted and entries deleted are reported as explicit states.
  - Waiting: while idle, a read blocks (`BytesToWaitFor = 1`) and is cancelled with `CancelSynchronousIo`.
- **`JournalMonitor`** (`FolderSize.Storage`).
  - **Batches.** Each batch reads from the stored cursor and collects the identities over a 500 ms window. It then re-queries them with the file layout provider and applies states, failures and the new cursor in one transaction.
  - **Skipped records.** Records for the index's own directory and for NTFS metadata are skipped, while the cursor still advances.
  - **Start-up check.** At start it checks the journal identity and that the cursor is inside the retained range.
- **Pending table** (schema v2, maintainer decision 2026-11-29).
  - If a re-query fails, its identities are stored with the directory the journal named. Each adds one unknown contribution there, so no total that might be wrong is shown as complete.
  - They are retried with exponential backoff, from 1 s up to 5 min, and resolved by the next state read for them.
- **`Reconciler`** (initial build, SPEC §5.4).
  - **Capture.** Record the journal position, then build the staging index.
  - **Replay.** Replay the journal from that position, up to three passes, until a pass touches fewer than 100 identities.
  - **Confirm and publish.** Check that no history was lost and the journal is the same one, then publish with the cursor at which the last pass started.
  - **Retry.** It retries up to three times when history is lost during the build, then reports that the journal is too small.

## Findings

### The journal

- **The retained range starts at `FirstUsn`, not `LowestValidUsn`.**
  - On a wrapped 1 MB journal, `FirstUsn` advanced to `0x6340000` while `LowestValidUsn` stayed 0 [M].
  - A gap check on `LowestValidUsn` alone misses the gap, and the first version did. The check now uses the larger of the two.
  - Reading from below the range also fails with `ERROR_JOURNAL_ENTRY_DELETED`, so a stale index was never served even before the fix.
- **NTFS caps the journal size by volume size.** With 32 MB requested [M]:

  | Volume | Journal created |
  |---|---|
  | 1 GB | 1 MB maximum, 256 KB delta |
  | 8 GB | 2 MB, 512 KB delta |
  | 24 GB and 64 GB | 32 MB, delta raised to 8 MB |

  Administrator guidance on journal size needs this measured on real volume sizes.
- **Deleting a journal finishes in the background.** Creating one straight after failed with error 1178, "the volume change journal is being deleted" [M].
- **No journal.** With no journal, the build reports "No change journal is active on the volume; an administrator must create one" and does nothing else [M].
- **`fsutil usn createjournal` syntax.** The volume comes before the options. With the options first, they are ignored silently and the default size is used [M].

### Ordering cases found by the tests, now handled

Each of these is a case where the stored tree is temporarily behind the volume. In every one, the result stays consistent and incomplete until the identity behind it is re-read [M, model tests and real churn]:

1. **A new directory whose own re-query is pending,** while its children have already been applied under it. When it resolves, it adopts the children's totals instead of starting at zero.
2. **A directory move whose new parent, in the stored tree, is still below it,** because a directory between them is pending. The move waits as pending instead of being rejected.
3. **A directory deleted while a child's move away from it is pending.** The child's subtree is an orphan until the move resolves; propagation stops there instead of failing.
4. **A name taken by a new identity while the index still holds it for an old one** (rename, then reuse of the name). The old holder's entry is removed with its contribution, and the old identity becomes pending.
5. **A directory reported with two names by a re-query,** caught mid-change. It is retried, not applied.
6. **The same name reported twice for one file in a re-query.** It is kept once and counted: 73 times in one run of about 1,000 re-queried identities.
   - **Possible cause** [A]: the file-reference filter matches the record number only, so a requested stale reference returns the record's new file as well. Not verified.

### Convergence, crash, gap and reset

| Test | Runs | Result |
|---|---|---|
| Churn during monitoring, then quiesce and compare with a fresh build (`converge`, 20–30 s of churn, about 1,000–2,000 operations) | 16 on the final code | **15 equal to a fresh build.** One early run (seed 3, 472 directories) had 3 directories differing, with nothing pending; the cause is **not found**, and it did not recur in 15 later runs |
| Churn during the initial build (500,000-file volume, 5.3 s build) | 8 of the above | All equal; 97–126 identities reconciled in 1–2 passes |
| Monitor killed 30 times at random during churn (`crash-monitor`) | 1 | Invariant held after every kill; after restart and quiesce, 21,931 directories equal to a fresh build, 0 pending |
| Gap: wrap the 1 MB journal while stopped (`gap-test`) | 1 | Detected as `EntriesDeleted` at monitor start; the rebuild equalled a fresh build |
| Reset: delete and recreate the journal while stopped (`reset-test`) | 1 | Detected as `Reset`; the rebuild equalled a fresh build in 21,931 directories |
| Self-exclusion: index on the monitored volume (`idle`) | 1 | The index's own records were skipped; the loop settled with no further batches |

### Measurements

- **Latency.** From a file's close to its index commit: median 306 ms, 95th percentile 557 ms, maximum 568 ms, over 200 files [M].
- **Idle cost.** 0 ms of process CPU over 60 s, because the monitor blocks in the journal read [M].
- **Real-world sample.** The guest's own `C:` produced 15 records in 60 s while idle. Counts only [M].

## Unit tests

- **`FolderSize.Indexing.Tests`: 40 pass.** They include 7 journal-record parser tests on synthetic and malformed buffers.
- **`FolderSize.Storage.Tests`: 25 pass.** They include the pending-table transitions, the reused-name eviction case and a failure-injection model test. That test runs 400 random updates per seed, a third with simulated re-query failures, retries everything pending at the end, and checks against the model. It passed 5 seeds in the routine run and 30 more seeds once [M].

## Open points

- **The one unexplained convergence failure** (seed 3, 3 directories). More soak runs, and a per-directory diff that names the identities involved, are the next step.
- **Retry interval and batch parameters.** They are provisional (1 s to 5 min backoff, 500 ms window, 20,000 identities per batch) and not tuned under sustained heavy churn.
- **Fallback rebuild interval.** For volumes where the layout query is unavailable (maintainer decision: periodic rebuilds); not built.
- **Pending marker placement.** A pending identity marks the directory the journal named. When that directory is unknown, it marks the root, which is coarse.
- **Batch atomicity.** A re-query failure fails the whole batch's identities, not just the failing one, because the layout query is all-or-nothing per call.
