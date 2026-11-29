# ADR-001: Initial NTFS indexing mechanism

**Status:** Proposed (direction agreed; directory provider built and measured in a virtual machine; accelerator not yet built)  
**Last updated:** 2026-11-29  
**Specification:** docs/spec/indexing.md (§5), docs/spec/accounting.md (§6), docs/spec/performance.md (§12)  
**Research notes:** docs/research/indexing-harness-notes.md · **Raw results:** docs/benchmarks/2026-11-29-phase0b-vm/

Evidence labels: **[D]** documented by the vendor, **[I]** seen in an existing implementation or published measurement, **[M]** measured in this project, **[A]** assumption, **[E]** estimate, **[P]** needs a proof of concept.

## Context

The service needs, for every object on a fixed local NTFS volume: file identity, parent, logical and allocated size, attributes, reparse identification and hard-link relationships. It must get them read-only, without a kernel driver, from C# on .NET 10 (ADR-003), and then keep them current from the USN journal by re-reading current state (ADR-005). The background assessment (`docs/research/Initial NTFS Indexing Architecture Assessment.md`) compared six mechanisms. It recommended building the documented directory provider first, as fallback and correctness oracle, and evaluating `FSCTL_QUERY_FILE_LAYOUT` behind three gates.

## Constraints

- Read-only handles and documented APIs; no raw MFT parsing; no USN records as a source of sizes; no journal creation or resizing (SPEC §5, Phase 0B brief).
- Explicit unknown and incomplete states; nothing presented as complete that is not (SPEC §5.4).
- Every offset and length from a native buffer is bounds-checked; size arithmetic is checked (project code standards).

## Alternatives considered

| # | Option | Disposition | Evidence |
|---|---|---|---|
| 1 | .NET `FileSystemEnumerable` | Benchmark baseline only | No file IDs, allocated sizes or reparse tags [D]. Measured 1.03 s warm and 7.28 s guest-cold for 1.04 million entries; it also skips inaccessible directories silently [M] |
| 2 | `GetFileInformationByHandleEx(FileIdExtdDirectoryInfo)` | **Built.** Supported fallback and candidate sole provider | Fixture totals exact; 1.25 s warm, 7.97 s guest-cold for 1.04 million entries [M]; details below |
| 3 | `FSCTL_ENUM_USN_DATA` | Rejected for indexing | No size fields [D] (assessment) |
| 4 | `FSCTL_QUERY_FILE_LAYOUT` | Gated accelerator; **not built** | Driver-kit documentation and wimlib use [D, I] (assessment). Step 9 of the brief not started |
| 5 | `FSCTL_GET_NTFS_FILE_RECORD` | Rejected for version 1 | One record per call, needs an attribute parser [D, A] (assessment) |
| 6 | Raw MFT | Rejected for version 1 | Parser, security and maintenance cost (assessment) |

## Decision / recommendation

**No decision is taken here.** Recommendation for the maintainer:

1. **Keep the directory provider (option 2) as the baseline provider. Treat it as the likely sole provider unless option 4 clears its gates.**
   - It produced exact per-directory totals on a fixture covering hard links, junctions, symbolic links, sparse, compressed and resident files, a named stream, DOS short names, a path over 400 characters and an access-denied directory [M].
   - On 1.04 million entries it took 1.25 s warm and 7.97 s guest-cold, well inside the §12 planning target of 15 s per million [M]. These are virtual-machine results, not the reference system.
2. **Do not rely on directory-entry sizes for files with more than one name.**
   - Writing through one hard link updates only that name's directory entry; the other names stay stale indefinitely [M].
   - Correct those entries from the file record (`OpenFileById` + `FileStandardInfo`, the prototype `FileStateReader`), at one handle open per multi-link file. Measure that cost on a real system volume before committing to it [P].
3. **Do not use `FindFirstFileNameW` as the link-set re-query.**
   - With backup privilege enabled, it still stopped with access denied on a name inside a directory only SYSTEM can list, returning 3 of 4 names [M].
   - It reports the failure, and `NumberOfLinks` exposes the gap, so it never silently under-reports. But it cannot complete the set.
   - Test `NtQueryInformationFile(FileHardLinkInformation)` by file ID next; it returns parent IDs and names with no path resolution [P]. Then test option 4's file-reference filter in step 9 [P].
4. **Build option 4 (step 9) next**, and decide on it only through its three gates in §5.2.
   - On this evidence the directory provider is not slow enough on warm or guest-cold runs for option 4's speed gate to be easy to meet. Its stronger case may be correctness rather than speed: names and sizes come from the file record, so there is no stale-copy problem, and it lists every link [I]. That is not yet measured.

What changed since the previous revision: this record had no measurements. Recommendations 2 and 3 are new, and come from steps 6 and 7. Recommendation 1 is unchanged in direction, now with evidence.

## Trade-offs

- Option 2 walks a tree. A directory moved during the walk can be missed, so the reconciliation pass must re-enumerate moved subtrees (SPEC §5.1) [A, not yet tested].
- Cold cost is roughly one random metadata read per directory [A]. On a hard disk this may dominate; not measured.
- Correcting multi-link entries adds per-file opens. These are the operation the assessment measured at 45 µs or more each [I].
- Option 4 avoids both problems but relies on an interface documented for drivers [D].

## Evidence and exact environment

- **Environment.** Hyper-V Generation 2 guest; Windows 11 Pro x64 26H2, OS build 26300.9457; 8 virtual processors on an AMD Ryzen 7 5700X host; 3.7 to 5.3 GB visible memory (dynamic memory). Fixture volumes are dynamic VHDX files on the guest system disk, NTFS, 4 KiB clusters. Defender real-time and tamper protection on; Memory Integrity off in the guest; User Account Control set to "never notify". .NET SDK 11.0.100, runtime 10.0.15, x64. Filter drivers and binary hashes are in `docs/benchmarks/2026-11-29-phase0b-vm/environment.json` [M].
- **Fixture comparison.** 24 of 24 directories equal their known totals [M]. Without backup privilege the access-denied directory is reported as a failure (error 5), and it and the root are marked incomplete [M].
- **Large tree.** 1,000,000 files in 40,200 directories. The provider's root total equals the generator's sum, 749,494,980 bytes [M].
- **Timings.** Medians of 5 runs, spread under 3 % for every configuration [M]. Guest-cold means a VHDX remount before each run; host caching of the VHDX file was not controlled.
- **Staleness and link enumeration.** Tables are in the research notes, steps 6 and 7 [M].
- **Unit tests.** 22 tests of parsing (malformed buffers included), rules and aggregation [M].

## Known limitations

- All measurements are from one virtual machine. Nothing ran on physical NVMe, SATA SSD or HDD, on a real Windows system volume, or on 5 to 10 million objects.
- The benchmark tree has small directories, no hard links and no reparse points.
- The fixture lacks a volume mount point, cloud placeholders, other reparse tags (deduplication, WOF), a 500,000-entry directory, and churn during enumeration.
- Option 4 was not built, so its three gates are **not run**.

## Compatibility, security and licensing impact

- **Compatibility.** Option 2 uses documented Win32 calls available since Windows 8 [D]. It was tested on one Windows build.
- **Security.** Handles are read-only. Backup privilege is needed to see every directory, and its absence is reported, never hidden [M]. The parser rejects malformed buffers (unit-tested).
- **Licensing.** No third-party code or package is used; the Windows declarations were written from the SDK headers.

## Acceptance gates

1. Fixture comparison exact, with explicit failure without backup privilege: **met for option 2** [M].
2. Link-set re-query that is complete or explicitly incomplete: **not met** by `FindFirstFileNameW` (explicitly incomplete only); an alternative is to be tested [P].
3. Stale multi-link entries corrected before totals are published: designed, not implemented [P].
4. Option 4 gates of §5.2 (service context, totals equal to option 2, at least 2 times faster cold on NVMe or 5 times on HDD): **not run**.
5. Performance against §12 on the reference system: **not run** (virtual-machine results only).

## Rollback or revisit conditions

- If option 4 fails any of its gates, ship option 2 alone.
- If correcting multi-link entries costs more than the §12 build budget on a real system volume, revisit: option 4, `FileHardLinkInformation`, or an accounting change through ADR-006.
- If a Windows update changes the `FILE_ID_EXTD_DIR_INFO` layout, the parser rejects the buffers and reports every directory as failed. Revisit the parser then.
