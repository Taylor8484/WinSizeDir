# Phase 0B: file layout provider against the directory provider, 2026-11-29 (virtual machine)

**These are virtual-machine results**, not the SPEC §12 reference system (physical NVMe). Same guest, volume and method as `../2026-11-29-phase0b-vm/README.md`, with one difference: every configuration covers the **whole volume** `S:\` rather than the `S:\bench` subtree, because the file layout query always covers a whole volume.

- `raw.jsonl`, `environment.json`, `summary.md`: as in the earlier run.
- Volume: 1,040,204 entries, 40,203 folders. Both providers' totals sinks gave the same root total, 749,495,068 bytes, complete, in every run.
- Layout provider, per run: 4,937 calls with a 1 MiB buffer, 1,040,232 file records, 27 skipped as NTFS metadata, no buffer growth, no reparse points.

## Results (medians of 5 runs; full table in `summary.md`)

| Configuration | Warm | Guest-cold | CPU warm | Peak working set |
|---|---|---|---|---|
| Layout provider, null sink, 64 KiB | 2.76 s | not run | 2.80 s | 26 MB |
| Layout provider, null sink, 1 MiB | 2.74 s (2.69–2.77) | **3.53 s** (3.50–3.55) | 2.78 s | 27 MB |
| Layout provider, null sink, 4 MiB | 2.76 s | 3.51 s | 2.78 s | 30 MB |
| Layout provider, totals sink, 1 MiB | 2.92 s | not run | 2.95 s | 165 MB |
| Directory provider, null sink, 64 KiB | **1.21 s** (1.21–1.26) | 7.79 s (7.71–7.82) | 1.23 s | 34 MB |
| Directory provider, totals sink, 64 KiB | 1.52 s | not run | 1.55 s | 165 MB |
| .NET baseline | 1.00 s | 7.19 s | 1.02 s | 31 MB |

## Reading the numbers

- **Warm:** the layout provider was **2.3 times slower** than the directory provider (2.74 s against 1.21 s) [M].
- **Guest-cold:** it was **2.2 times faster** (3.53 s against 7.79 s) [M].
- **Where the time goes:** for the layout provider, CPU time is almost equal to wall time, both warm and cold. Its cost is processor time in the query, not waiting for the disk [M, as process CPU time; that this time is spent inside the file system is an assumption]. The directory provider is the opposite: cheap warm, dominated by metadata reads cold.
- **Buffer size** made no measurable difference to the layout provider from 64 KiB to 4 MiB [M].
- **Against gate 3 of SPEC §5.2:** the gate asks for at least 2 times faster cold on NVMe, or 5 times on HDD.
  - In this guest the layout provider is 2.2 times faster guest-cold.
  - That is not NVMe evidence, and the host's own caching of the VHDX was not controlled, so the gate is **not shown to be met**.
  - It is slower warm.
  - The directory provider already meets the §12 enumeration target in this guest. By the gate's own wording ("do not ship extra complexity for a small gain"), speed alone does not justify the accelerator here.
