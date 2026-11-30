# Phase 2 journal-driven updates, 2026-11-29 (virtual machine)

**These are virtual-machine results.** They come from the guest described in `docs/dev-environment.md`, running Windows 11 26H2 build 26300.9457 on x64. Visible memory was 7.3 GB, of which 1.5–2.2 GB was free during these runs. Defender real-time protection was on.

The volumes are synthetic VHDX volumes, each with a USN journal created for these tests under the maintainer's decision of 2026-11-29:

| Volume | Size | Journal | Contents |
|---|---|---|---|
| `U:` | 64 GB, dynamic | 32 MB | 500,000 bulk files plus the churn folders. Used for every test except the gap test |
| `R:` | 1 GB | 1 MB | The fixture tree. Used for the gap test |

The index databases were on the guest system disk, except in the self-exclusion run.

| File | Command | What it records |
|---|---|---|
| `converge-soak.jsonl` | `indexing-harness converge --seed 12..16 --monitor-seconds 30` | Five convergence runs: churn during the initial build and during 30 s of monitoring, then quiesce and compare with a fresh build |
| `reset.json` | `reset-test` | The journal is deleted and recreated while the monitor is stopped |
| `latency.json` | `latency --files 200 --interval-ms 50` | Time from a file's close to the commit of the batch that applied it |
| `idle-index-elsewhere.json` | `idle --seconds 60` | Idle batches and CPU, with the index on another volume |
| `idle-index-on-volume.json` | `idle --dir U:\fsindex --seconds 60` | The same, with the index on the monitored volume (self-exclusion) |
| `soak-v-1.jsonl`, `soak-v-2.jsonl`, `soak-v-3.jsonl` | `converge --root V:\ --seed 101..119 --monitor-seconds 20` | 19 more convergence runs on an empty 32 GB volume with a 32 MB journal (the conditions of the one failed run), with diagnostics and a still-journal check; all exact |
| `journal-sample-guest-c.json` | `journal-sample --root C:\ --seconds 60` | The guest's own `C:` journal: counts by reason only, no names |

## Results

| Test | Result |
|---|---|
| Convergence soak, 5 seeds | Every run: 0 differing directories and 0 pending after quiesce. Each run had about 22,000 directories and about 2,040 churn operations; the build took 5.2–5.3 s and needed 97–126 reconciled identities over 1–2 passes |
| Reset | Detected as `Reset` at monitor start; the rebuild equalled a fresh build in all 21,931 directories |
| Latency, close to commit | 200 of 200 files applied: minimum 19 ms, median 306 ms, 95th percentile 557 ms, maximum 568 ms |
| Idle, index elsewhere | 60 s: 0 batches, 0 ms of process CPU |
| Idle, index on the monitored volume | 60 s: 0 batches; the index's own records were skipped (43 in total), and the loop settled with 0 ms of CPU |
| Guest `C:` sample | 15 records in 60 s (0.25 per second), 5 distinct identities |

The latency figures fit the spec's proposed 500 ms collection window, against the §12 planning range of 0.5–2 s. They are a VM measurement at a light load. The `C:` sample shows only that an idle guest generates very little; it is not a load test.
