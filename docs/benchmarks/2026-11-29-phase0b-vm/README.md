# Phase 0B enumeration benchmark, 2026-11-29 (virtual machine)

**These are virtual-machine results.** They are not the SPEC §12 reference system (physical NVMe), and they must not be quoted as such.

- `raw.jsonl`: one JSON line per recorded run, as printed by `indexing-harness enumerate`, plus `mode` and `run`.
- `environment.json`: the guest, filters, Defender state, tool versions and the SHA-256 of the harness and library binaries that ran.
- `summary.md`: medians and spread, produced by `tests/indexing-harness/summarize.ps1`.

## What was measured

- **Tree.** `S:\bench` on a dynamic VHDX (`FSBENCH`) on the guest's system disk. 1,000,000 files in 40,000 leaf directories under 200 top directories: 1,040,200 entries. Sizes are 0 to 1,499 bytes, 749,494,980 logical bytes in total, made by `indexing-harness generate`. No hard links or reparse points.
- **Provider and sink.** Enumeration only (SPEC §12 phase separation). The directory provider ran into a null sink (buffer 4 KiB to 4 MiB), a counting sink and the totals sink. The .NET `FileSystemEnumerable` baseline counts only, since it has no file IDs.
- **Warm.** One unrecorded run, then five recorded runs back to back.
- **Cold.** The VHDX was detached and attached again before each of five runs. That empties the guest's cache for the volume. The Hyper-V host may still have the VHDX file in its own cache, so these runs are **guest-cold**, not device-cold.
- **Machine.** Hyper-V guest, build 26300.9457, 8 virtual processors on a Ryzen 7 5700X host, 5.3 GB visible memory during the run (dynamic memory). Defender real-time protection on. Binaries built from commit `09c2864` plus uncommitted Phase 0B changes; their hashes are in `environment.json`.

## Results (medians of 5 runs; full table in `summary.md`)

| Configuration | Warm wall time | Guest-cold wall time | Notes |
|---|---|---|---|
| Directory provider, null sink, 64 KiB buffer | 1.25 s (1.24–1.28) | 7.97 s (7.91–8.07) | 0.83 million entries/s warm |
| Directory provider, null sink, 1 MiB buffer | 1.51 s | 8.19 s | |
| Directory provider, null sink, 4 KiB / 256 KiB / 4 MiB | 1.23 s / 1.31 s / 2.33 s | not run | |
| Directory provider, counting sink, 64 KiB | 1.22 s | not run | sink cost not measurable at this scale |
| Directory provider, totals sink, 64 KiB | 1.46 s | not run | +148 MB managed allocations: the harness aggregator keeps a record per file identity |
| .NET baseline | 1.03 s (1.01–1.09) | 7.28 s (7.21–7.34) | no file IDs, allocated sizes or reparse tags |

Peak working set was 31 to 38 MB for every configuration except the totals sink (165 MB). The process I/O counters reported 0 read operations in every run. Directory queries are not counted as reads by `GetProcessIoCounters`, so these counters do not measure file-system I/O here [M].

## Reading the numbers

- **Against the §12 target** of under 15 s per million objects, enumeration alone took 1.2 s warm and 8.0 s guest-cold for 1.04 million entries in this guest [M]. That is not evidence for the reference NVMe system, nor for a device-cold run, nor for a real system volume with its hard links and much larger directories.
- **Buffer size.** On this tree a larger buffer was slower: 4 MiB took 1.9 times as long as 64 KiB [M]. The tree has about 26 entries per directory, so every call used a small fraction of the buffer. The likely cause is per-call work proportional to the buffer size [A]. Large directories were not tested, and a 500,000-entry directory is still needed before choosing a size. 64 KiB is the provider default.
- **Against the baseline.** The .NET baseline was 18 % faster warm and 9 % faster guest-cold [M], and it delivers less: no file IDs, no allocation sizes, no reparse tags, no explicit failures (it skips inaccessible directories). It remains a timing reference only.
- **Guest-cold.** Guest-cold runs were about 6.4 times slower than warm runs for both providers [M]. The time is dominated by reading directory metadata, not by the provider's own work.
