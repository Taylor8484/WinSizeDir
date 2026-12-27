# ADR-005: USN journal monitoring with state-based updates

**Status:** Proposed (direction agreed; journal monitor, pending table and reconciled build built and tested in Phase 2)  
**Last updated:** 2026-12-27  
**Specification:** docs/spec/continuous-indexing.md (§7), docs/spec/indexing.md (§5.4)  
**Research notes:** docs/research/journal-notes.md · **Raw results:** docs/benchmarks/2026-11-29-phase2-journal-vm/

Evidence labels: **[D]** documented by the vendor, **[I]** seen in an existing implementation, **[M]** measured in this project, **[A]** assumption, **[P]** needs a proof of concept.

## Context

The index must stay current after its initial build, without full rescans, and converge on the true state once activity stops. NTFS's change journal says which identities changed, but carries no sizes [D]. The design re-reads current state for every identity the journal names and applies the difference atomically with the journal cursor.

## Constraints

- **Read-only.** Only journal reads. Never create, resize or delete a journal from product code (SPEC §5.4; maintainer decision of 2026-11-29: test volumes only, by test tooling).
- **No silent loss.** No skipped history and no false completeness: a gap or reset makes the index stale.
- **Failures.** A failed re-query is not a deletion (§7). Failed identities go to a durable pending table, and the cursor may advance (maintainer decision of 2026-11-29).
- **Provider.** Journal-driven updates cover the file layout provider only. The fallback is periodic rebuilds (maintainer decision of 2026-11-29).

## Alternatives considered

| Alternative | Status | Reason |
|---|---|---|
| Re-read current state for each touched identity, applied with the cursor in one transaction | **Built** | Sizes never come from the journal; replay is idempotent [M] |
| Apply journal reasons as deltas | Rejected | The journal has no sizes [D], and one record is not one change |
| Hold the cursor back while any re-query fails | Not chosen | One stuck file would stall the volume (maintainer decision) |
| Periodic rescans | Fallback only | No scheduled full rescans when healthy (§12) |

## Decision / recommendation

**No decision is taken here.** Recommendation: adopt the Phase 2 design as built.

1. **The reader.** It queries and reads the journal on a read-only volume handle, with a blocking read while idle. It parses `USN_RECORD_V2` with bounds checks.
2. **Batches.** A 500 ms window and at most 20,000 identities per batch. The touched identities are re-queried with the file layout filter and applied with the cursor in one transaction.
3. **Pending table.** Failures are kept durably and retried with backoff from 1 s up to 5 min. Each pending identity marks its directory incomplete.
   - When a query fails because of what it returned, the batch is halved until the file responsible is alone (2026-12-27; `BatchRequery`). At most 64 calls may fail per batch; the groups left then become pending whole. Errors that affect every file alike, such as a volume that cannot be opened, are not split.
4. **Out-of-order states.** A state that cannot apply cleanly is deferred or evicted into the pending table rather than rejected:
   - a directory with an impossible name count;
   - a move under a still-stale part of the tree;
   - a name still held by an old identity.
5. **Initial build.** Capture the journal position, build, replay up to three passes, confirm no history was lost, and publish with the cursor at which the last pass started.
6. **Start-up check.** Gap and reset are checked at monitor start. A cursor below the larger of `FirstUsn` and `LowestValidUsn`, or a changed journal ID, makes the index stale and triggers a rebuild.
7. **Self-exclusion.** Records under the index's own directory are skipped, and the cursor still advances.

## Trade-offs

- **Coarse failures in the initial build.** The layout query is all-or-nothing per call. Batches are split after a failure, but one malformed entry still fails an initial build. That is safe, but coarse.
- **Coarse markers.** Pending markers on the root, used when the journal's parent is unknown, make the whole volume show incomplete until resolved.
- **Seconds, not milliseconds.** The 500 ms window trades latency for fewer, larger transactions.

## Evidence and exact environment

- **Environment.** Hyper-V guest, Windows 11 26H2 build 26300.9457, x64. Synthetic VHDX volumes with test journals of 1 MB and 32 MB (`docs/dev-environment.md`).
- **Unit and model tests** [M]:
  - 40 indexing tests, including 7 on parsing the journal records;
  - 25 storage tests, including pending transitions and name-reuse eviction;
  - a failure-injection model test over 35 seeds, the 5 in the routine run plus 30 more run once.
- **Convergence under churn** [M]. Churn ran during the build and during monitoring, then quiesced, and the index was compared with a fresh build:
  - **34 of 35 runs on the final code were equal.** One early run had 3 of 472 directories differing; the cause is not found, and it did not recur in the 34 runs after it, 19 of them on the conditions of the failed run.
  - **8 of those runs overlapped a 5.3 s build** of 500,000 files and were all equal.
- **Crash, gap and reset** [M]:
  - 30 random kills of the monitor during churn: the invariant held after every kill, and the index converged after restart.
  - A wrapped journal was detected as `EntriesDeleted`, and the rebuild was equal to a fresh build.
  - A deleted and recreated journal was detected as `Reset`, and the rebuild was equal.
- **Latency and idle cost** [M]:
  - close to commit: median 306 ms, 95th percentile 557 ms, maximum 568 ms;
  - idle CPU 0 ms over 60 s;
  - self-exclusion settles.
- **Measured journal behaviour** [M]:
  - `FirstUsn`, not `LowestValidUsn`, bounds the retained range;
  - NTFS caps journal size by volume size;
  - journal deletion finishes in the background.

## Known limitations

- One unexplained convergence failure (see above), not reproduced in 34 later runs.
- The layout re-query filter matches record numbers, not full references, which is why names can come back twice [M]. The state handling copes with it, because states are keyed by the reference returned. But the filter is not an identity check, and the design must keep treating it as a record lookup.
- Tuning is open: batch window, batch size and retry backoff. Nothing was tested under sustained heavy churn, or at 5 to 10 million objects.
- The fallback's periodic rebuild is not built.
- **Sparse files can overflow the sums.** Sizes are added with checked arithmetic, so an overflow is an error, not a wrong total. But sparse files and sparse named streams can claim enormous sizes at almost no cost, so a user might be able to stop indexing of a volume by creating enough of them [A]. The totals, and the diagnostic `NamedStreamBytes` counter in `FileLayoutProvider`, are both exposed. An overflow should become an unknown size instead. Fix before the service runs on a machine with untrusted users.
- **Stopping relies on cancelling the read.** An idle monitor waits in a journal read that only new records or a cancel can end; the control code's timeout repeats rather than returning ([READ_USN_JOURNAL_DATA_V0](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ns-winioctl-read_usn_journal_data_v0)) [D]. The cancel is repeated until the loop ends. Overlapped I/O would be the alternative if that proves unreliable.
- Power loss during monitoring was not tested; the crash test killed the process only.

## Compatibility, security and licensing impact

- **Compatibility.** The journal calls are documented Win32 [D]. `USN_RECORD_V2` only: a newer major version is rejected and reported, not guessed.
- **Security.** Read-only volume handle; no journal changes from product code. No names are logged.
- **Licensing.** No new dependencies.

## Acceptance gates

1. **Quiescent convergence equals a fresh build:** 34 of 35 runs on the final code were exact [M]. The 34 runs after the one failure were all exact, 19 of them on the conditions of the failed run. The failure is still unexplained, so this gate is **not declared met**. Whether 34 clean runs with diagnostics in place are enough is the maintainer's call.
2. **No lost updates under crash:** met, 30 kills [M].
3. **Gap and reset detected, never skipped:** met [M].
4. **No false completeness:** met by construction and the model tests [M]. Not independently audited.
5. **Self-generated feedback loop absent:** met [M].
6. **Measured latency and idle cost:** met in a VM [M]. Not run on reference hardware.

## Rollback or revisit conditions

- If the convergence failure reproduces and points at a design flaw rather than a bug, revisit the batch and ordering model.
- If journals on real volumes prove too small for real churn, revisit with administrator guidance and rebuild limits.
- If the layout query becomes unavailable for user mode, the fallback (periodic rebuilds) becomes primary for that build.
