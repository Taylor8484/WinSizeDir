# Phase 1 index build, 2026-11-29 (virtual machine)

**These are virtual-machine results**, not the SPEC §12 reference system. Same guest and benchmark volume as `../2026-11-29-phase0b-layout-vm/`.

- `raw.jsonl`: one line per recorded run from `indexing-harness index-build`.
- `environment.json`: guest, SQLite build and harness binary hash.
- Method: `tests/indexing-harness/bench-index.ps1`. One unrecorded run, then five recorded runs, each building and publishing a new generation of the whole `S:\` volume with the file layout provider, warm cache. The database is on the guest system disk (`C:\FolderSizeFixtures\db-bench`). The build was verified before publish in every run.

## Results (medians of 5 runs; minimum to maximum in brackets)

| Phase | Time |
|---|---|
| Enumeration and load (layout provider into the staging database, 50,000-record transactions) | 6.31 s (6.20–6.43) |
| Secondary index on `entries(ref)` | 0.55 s |
| Totals: compute in memory and write | 0.81 s |
| Verification: recompute from the stored rows and compare | 0.66 s |
| Publish: WAL checkpoint and pointer switch | 14 ms |
| **Whole build, end to end** | **8.40 s** (8.22–8.47) |

| Size and memory | Value |
|---|---|
| Records / objects | 1,040,204 / 1,040,205 (the root has no entry) |
| Database after publish | 98.8 MB, all names stored |
| WAL after the load | 6.6 MB; 0 after publish |
| Peak working set | 184 MB |
| Managed allocations | 1.48 GB over the run, mostly one string per name and boxed parameters |

Every run had no size conflicts, failed directories, orphans or unattached entries.

## Against the §12 planning targets

All of these are virtual-machine figures for 1.04 million objects:

- **Complete initial build, under 60 s per million.** 8.4 s, and it includes verification.
- **SQLite population, under 20 s per million.** About 3.6 s [E]: the enumeration-and-load time less the layout provider's warm enumeration time from the previous benchmark (2.74 s). The two were not measured separately in one run.
- **Database size, 100 MB per million as the optimization goal, 250 MB acceptable.** 99 MB, but the benchmark's names are short (`f0000123.bin`, 12 characters). Real volumes have longer names, so this does not show the goal is met in general [A]. File-name omission (§4) is not tested.
- **Peak build memory, under 400 MB per million.** 184 MB.

Not run: a cold cache, physical NVMe or HDD, a real system volume, and 5 to 10 million objects.
