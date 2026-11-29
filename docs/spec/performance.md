# SPEC section 12: Performance objectives and benchmarking

Part of the FolderSize specification. `SPEC.md` holds scope, the decision register and the map of all sections. Section numbers are kept so cross-references such as "see §10" still work.

## 12. Performance objectives and benchmarking

These are **engineering targets, not measured claims**. Reference environment: Windows 11 x64, 1 TB NVMe SSD, modern CPU, 16 GB RAM, about 1 million filesystem objects. File count, not disk capacity, drives index size. Measure cold and warm separately.

| Metric | Target / planning baseline |
|---|---|
| Metadata enumeration | <15 s per million objects on reference NVMe; evaluate cold vs warm |
| SQLite population | <20 s per million |
| Initial folder aggregation | <2 s per million |
| Complete initial build | <60 s per million on reference system |
| Persistent database | 100 MB/million optimization goal; 250 MB/million acceptable design target; measure WAL/staging separately |
| Typical 1 TB Windows drive database | 100–500 MB illustrative for 1–2 million objects, not capacity-based guarantee |
| Steady-state service working set | <50 MB aspirational; record private bytes and working set separately |
| Peak build memory | <400 MB/million proposed target; use bounded strategies for larger drives |
| Cached backend query | <5 ms typical; report latency distributions and batch size |
| Explorer hook | No synchronous backend wait; measure p50/p95/p99 and UI responsiveness |
| Typical update latency | 0.5–2 s after observable change/file close; not guaranteed during churn |
| Idle CPU | Near 0%; report measured idle and background disk activity |
| Scheduled full-volume scans | None in healthy normal operation |
| Runtime network dependency / custom driver | None |

Benchmarks: use common sink and identical semantics across optimized .NET baseline, directory and file-layout candidates. Separate enumeration (null/count sink), persistence, aggregation, reconciliation and publication timings. Include synthetic 1M files/40k directories, real Windows system volume, 5–10M objects, large flat directory, SATA SSD and HDD. Include hard links, sparse/compressed/resident files, ADS, cloud placeholders, mount points, reparse tags, long paths, renamed/moved subtrees, permission boundaries. Use real Windows hosts or clearly identified VMs; document build, hardware, filters, Defender state, cache state and workload. Five runs or more where practical; median and spread, CPU, peak memory, allocations, disk bytes/I/O and calls per second. Do not extrapolate warm-cache enumeration measurements into cold end-to-end guarantees. Test buffer sizes 64 KiB–4 MiB and modest concurrency. Publish harness and raw results; no invented measurements.

Correctness: deterministic fixtures with known sizes plus independent privileged reference walk, per-directory comparison, hard-link and reparse rules, and churn tests (create/delete/resize/move/link while indexing; quiesce; compare to fresh rebuild). Test service/SQLite crash and restart, journal gap/reset, drive disconnect/identity change, disk full, malformed input, permission revocation, unsupported Windows build and integration disable. Every unexplained mismatch is a bug, not a performance trade-off.
