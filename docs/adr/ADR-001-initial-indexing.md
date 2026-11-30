# ADR-001: Initial NTFS indexing mechanism

**Status:** Accepted by the maintainer on 2026-11-29: option A. The file layout provider (`FSCTL_QUERY_FILE_LAYOUT`) is the primary provider for both the initial build and re-query. The directory provider is the fallback when the query is unsupported, using option C's per-file correction, and the correctness oracle. Gate 3 of SPEC §5.2 is reinterpreted as a correctness case, not a speed case. Validation on real hardware and on the host's build is still required before release.  
**Last updated:** 2026-11-29 (after step 9)  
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
| 4 | `FSCTL_QUERY_FILE_LAYOUT` | **Built** (step 9). Candidate primary provider and re-query | Fixture totals exact; complete link sets; sizes from the file record. 2.74 s warm, 3.53 s guest-cold on the whole 1.04-million-entry volume, against 1.21 s and 7.79 s for option 2 [M]. Documented for drivers only [D] |
| 5 | `FSCTL_GET_NTFS_FILE_RECORD` | Rejected for version 1 | One record per call, needs an attribute parser [D, A] (assessment) |
| 6 | Raw MFT | Rejected for version 1 | Parser, security and maintenance cost (assessment) |

## Decision / recommendation

**Decision (maintainer, 2026-11-29): option A.** The options and the recommendation below are the basis of that decision. The earlier recommendation is kept below as superseded.

### What step 9 changed

- **Totals.** Option 4 gave exact totals on the fixture. On every volume measured, it agreed with option 2 wherever option 2's directory entries were current [M].
- **Stale sizes.** Option 4 was right wherever option 2 was stale [M]:
  - the hard-link case from step 7;
  - 29 single-link files (32 MB) being written on the guest's live system volume.
- **Link sets.** Option 4 lists every name of a file with its parent, including names under directories only SYSTEM can list. Its file-reference filter re-reads scattered files in 10–15 µs each, with complete link sets [M]. That closes the re-query gap left by `FindFirstFileNameW`.
- **Speed.** Option 4 is not faster in a way the speed gate accepts. It was 2.2 times faster guest-cold and 2.3 times slower warm, in a VM, not on NVMe [M].
- **Privileges.** Option 4 needs no privilege beyond elevation (or LocalSystem). The minimum volume access is `FILE_READ_DATA` [M].

### Options for the maintainer

| | Option | For | Against |
|---|---|---|---|
| A | Option 4 as the primary provider, for both the initial build and re-query. Option 2 as the fallback when the query is unsupported, and as the test oracle | One mechanism for build and re-query, so the same semantics. Current sizes and complete link sets from the start. Faster when the cache is cold | The primary path depends on an interface documented only for drivers. Slower warm. Gate 3 as written (speed) is not met; accepting A means accepting correctness as the reason instead |
| B | Option 2 for the initial walk. Option 4's file-reference re-query for every file with more than one entry, and for every file the journal names. Fall back to `OpenFileById` + `FileStandardInfo` when the query is unsupported | Initial walk on the documented API. Hard-link correction is cheap: 35,253 multi-link files on the guest system volume, about 0.5 s at the measured rate [E] | Two mechanisms to keep consistent. Single-link files being written stay stale until their journal close record arrives. Still depends on option 4 for complete link sets |
| C | Option 2 alone. Correct multi-link entries with one `OpenFileById` + `FileStandardInfo` per file. Get link sets from `NtQueryInformationFile(FileHardLinkInformation)` | No driver-kit interface at all | `FileHardLinkInformation` is untested [P]. Per-file opens cost 45 µs or more each [I]. Two native calls per multi-link file |

**Recommendation: A**, with option 2 kept as both fallback and oracle.

- **Why A.** Correctness is the stronger argument: current sizes, complete link sets and visibility of WOF-hidden reparse points. One mechanism serving both the initial build and re-query removes a class of disagreement between the two.
- **Speed is not the reason.** A's warm time (2.7 s per million entries in this guest) is well inside the §12 target, and its cold time is better.
- **What accepting A changes.** It reinterprets gate 3. The gate was written as a speed test; accepting A means accepting a correctness-based case for the accelerator. That is a change to SPEC §5.2's gate, and it is the maintainer's decision.
- **The fallback.** If the query is unavailable, A falls back to C, not B.

### Earlier recommendation (2026-11-29, before step 9; superseded)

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
- **Unit tests.** 33 tests of parsing for both providers (malformed and cyclic buffers included), rules and aggregation [M].
- **Step 9 runs.** Probe output, gate 1 access and privilege runs, the LocalSystem run (through a one-off scheduled task, deleted afterwards), gate 2 crosschecks, re-query timings, and the guest system volume comparison (counts only, no names recorded) are in the research notes, "Step 9" [M]. Raw benchmark output is in `docs/benchmarks/2026-11-29-phase0b-layout-vm/`.
- **Volume security on VHDX.** On attached VHDX volumes, a non-elevated process could open the volume for `FILE_READ_DATA` and list every name, including names under SYSTEM-only directories. On the guest's normal system volume the same open was denied (error 5) [M]. Privilege conclusions are drawn from the system volume.

## Known limitations

- All measurements are from one virtual machine. Nothing ran on physical NVMe, SATA SSD or HDD, on a real Windows system volume, or on 5 to 10 million objects.
- The benchmark tree has small directories, no hard links and no reparse points.
- The fixture lacks a volume mount point, cloud placeholders, other reparse tags (deduplication, WOF), a 500,000-entry directory, and churn during enumeration.
- Option 4 was tested on x64, one Windows build, in a VM. ARM64, Windows 10, physical NVMe and HDD are not run.
- Reparse points hidden by the `Wof` filter come back with tag 0 from the per-file tag query, so option 4 classifies them as "other reparse point". Their logical size is counted correctly, but the classification is wrong. A tag source that sees them has not been tested [P].
- Option 4's extra info (per-file USN) was not requested or tested.

## Compatibility, security and licensing impact

- **Compatibility.** Option 2 uses documented Win32 calls available since Windows 8 [D]. It was tested on one Windows build.
- **Security.** Handles are read-only. Backup privilege is needed to see every directory, and its absence is reported, never hidden [M]. The parser rejects malformed buffers (unit-tested).
- **Licensing.** No third-party code or package is used; the Windows declarations were written from the SDK headers.

## Acceptance gates

1. Fixture comparison exact, with explicit failure without backup privilege: **met for option 2** [M].
2. Link-set re-query that is complete or explicitly incomplete: **met by option 4's file-reference filter** [M]. Not met by `FindFirstFileNameW`, which is only explicitly incomplete.
3. Stale entries corrected before totals are published: inherent in option A. Designed, not implemented, for option B [P].
4. Option 4 gates of §5.2:
   - **Gate 1, service context and read-only access:** met on x64 and one build, as an elevated administrator and as LocalSystem [M]. ARM64 and Windows 10 are not run.
   - **Gate 2, totals equal to option 2:** met. Every difference is explained by option 2's stale entries [M].
   - **Gate 3, speed:** not shown to be met: 2.2 times faster guest-cold in a VM, 2.3 times slower warm.
5. Performance against §12 on the reference system: **not run** (virtual-machine results only).

## Rollback or revisit conditions

- If Microsoft changes or restricts `FSCTL_QUERY_FILE_LAYOUT` for user-mode callers, or a supported build rejects it, ship the fallback (option C) as primary for that build and revisit.
- If the layout provider fails gate 1 or 2 on the host's module identity, on ARM64, or on physical NVMe or HDD, revisit before release.
- If cold or warm enumeration on reference hardware misses the §12 targets, revisit.

- If option 4 fails any of its gates, ship option 2 alone.
- If correcting multi-link entries costs more than the §12 build budget on a real system volume, revisit: option 4, `FileHardLinkInformation`, or an accounting change through ADR-006.
- If a Windows update changes the `FILE_ID_EXTD_DIR_INFO` layout, the parser rejects the buffers and reports every directory as failed. Revisit the parser then.
