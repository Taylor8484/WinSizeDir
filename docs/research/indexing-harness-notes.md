# Phase 0B indexing harness: notes

What was built and run for Phase 0B, with reproducible commands. Evidence labels as in the decision records: **[D]** documented by the vendor, **[I]** seen in an existing implementation, **[M]** measured in this project, **[A]** assumption, **[P]** needs a proof of concept.

Everything **[M]** here was measured on 2026-11-29 in the Hyper-V guest described in `docs/dev-environment.md`, against synthetic VHDX volumes created by `tests/indexing-harness/fixture.ps1`. No real volume was read. All results are virtual-machine results.

## Environment

- Hyper-V Generation 2 guest, Windows 11 Pro x64 26H2, OS build 26300.9457; 8 virtual processors (AMD Ryzen 7 5700X host), 3.7 GB visible memory; guest system disk `Msft Virtual Disk` (SAS bus).
- Fixture volumes: dynamic VHDX files under `C:\FolderSizeFixtures\` on the guest system disk, attached inside the guest, NTFS, 4 KiB clusters (quick format defaults). The host's own caching of the VHDX file is outside the guest's control.
- Microsoft Defender real-time protection on; tamper protection on.
- .NET: SDK 11.0.100 (pinned in `global.json`), runtime 10.0.15, target `net10.0-windows`, x64. Both installed in the guest with `winget` from the Microsoft packages, matching the host's versions (decision D3, 2026-11-29). Restore downloads the .NET 10 reference pack from nuget.org; no other package is used.

## Step 1: fixture volume

`fixture.ps1 create` makes a 1 GiB dynamic VHDX with one NTFS partition labelled `FSFIXTURE` at `R:`; `populate` builds `R:\fx` from a table in the script; `expected` writes the per-directory totals computed from the same table, without reading the disk.

| Directory | Contents | Expected logical total |
|---|---|---|
| (root) | `rootfile.bin` 50 B, plus everything below | 11,570,147 |
| `plain`, `plain\sub` | 1,000 + 2,000 B; 3,000 B | 6,000; 3,000 |
| `empty` | nothing | 0 (known empty) |
| `zero` | one 0-byte file | 0 |
| `resident` | 100-byte file (resident in the MFT record) | 100 |
| `sparse` | sparse file, logical 10 MiB, first 4 KiB written | 10,485,760 |
| `compressed` | 1 MiB file in an NTFS-compressed directory | 1,048,576 |
| `streams` | 5,000-byte file with a 7,000-byte named stream `extra` | 5,000 |
| `links\same`, `links\other` | `orig.bin` 4,096 B and hard link `link1.bin`; hard link `link2.bin` | 8,192; 4,096 |
| `denied` | `secret.bin` 6,000 B and hard link `link3.bin` to `orig.bin`; only SYSTEM may list it | 10,096 |
| `reparse` | junction `j` and directory symbolic link `ds` to `plain`, file symbolic link `s.bin` to `plain\a.bin` | 0 |
| `shortnames` | `Long File Name Number One.bin` 1,500 B, 8.3 names enabled on this volume | 1,500 |
| `longpath\…` | 8 nested 49-character directory names, `long.bin` 777 B more than 400 characters deep | 777 at every level |

`populate` checks its own result before the tree is used [M]: `sparse.bin` has the sparse attribute, `comp.bin` the compressed attribute, the named stream is 7,000 bytes, the three reparse points are reparse points, `dir /x` shows a `~1.BIN` short name, and listing `denied` without backup privilege fails.

Not covered by the fixture: volume mount points, cloud placeholders and other reparse tags, WOF-compressed files, and a directory with very many entries. They are listed as open below.

## Steps 2 to 4: harness, baseline and directory provider

- `src/FolderSize.Indexing`: the provider-facing types (`FsRecord`, `IIndexSink`, `NullSink`, `CountingSink`), the accounting rules (`AccountingRules`), the aggregator (`FolderTotalsSink`), the documented directory provider (`DirectoryProvider`), the re-query prototype (`FileStateReader`) and the bounds-checked parser of `FILE_ID_EXTD_DIR_INFO` buffers (`DirectoryInfoParser`). Native declarations are written by hand from the Windows SDK 10.0.26100.0 headers; no binding package is used.
- `tests/indexing-harness`: the elevated console (`indexing-harness.exe`), the fixture script, the benchmark runner and its summariser.
- `tests/indexing-unit`: 22 unit tests of the parser (malformed buffers included), the rules and the aggregation (hard links, reparse points, known zero, failure propagation, overflow, non-tree input, orphans). No test framework package: a small console runner.

Directory provider, as built [M by the runs below; design from SPEC §5.1]:

- The root is opened with `CreateFileW` for `FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES | SYNCHRONIZE`, full sharing, `FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT`. Every other directory is opened by its 128-bit file ID with `OpenFileById` and the same rights, so path length never matters. No file is opened.
- Entries come from repeated `GetFileInformationByHandleEx(FileIdExtdDirectoryInfo)` calls into one reused buffer (64 KiB by default) until `ERROR_NO_MORE_FILES`.
- Every entry offset, name length and size is checked before it is read; a malformed buffer stops that directory and is reported as a failure.
- Directory reparse points are reported and never opened; a directory that cannot be opened or read is reported to the sink with its Win32 error, and the aggregator marks it and every ancestor incomplete.
- `SeBackupPrivilege` is enabled on the process token before the walk.

## Step 5: fixture comparison

```powershell
pwsh -NoProfile -File tests\indexing-harness\fixture.ps1 expected                       # out\fixture\expected.json
out\dotnet\bin\IndexingHarness\release_win-x64\indexing-harness.exe compare --root R:\fx --expected out\fixture\expected.json             # elevated
out\dotnet\bin\IndexingHarness\release_win-x64\indexing-harness.exe compare --root R:\fx --expected out\fixture\expected.json --no-backup # elevated, privilege not enabled
```

| Run | Result |
|---|---|
| Elevated, backup privilege enabled | **pass**: 24 of 24 directories equal their known totals and entry counts, all complete; no failure, orphan or link disagreement. Entry kinds: 23 directories, 16 files, 2 directory reparse points, 1 file symbolic link [M] |
| Elevated, backup privilege not enabled | `denied` reported as a failure with error 5 from `OpenFileById`; `denied` and the root marked **incomplete** (10,096 bytes missing); the other 22 directories equal their totals [M] |
| Not elevated (privilege not held, error 1300) | Same as the previous row [M] |

No difference needed explaining: each SPEC §6 rule the fixture covers held as written.

- **Hard links:** counted once per entry, in every directory that holds one, including twice in the same directory.
- **DOS aliases:** a short name is not an extra entry. `FILE_ID_EXTD_DIR_INFO` has no short-name field at all.
- **Junctions and symbolic links:** contribute 0 and are not walked.
- **Named streams:** excluded, because `EndOfFile` is the unnamed stream.
- **Sparse and compressed files:** count their logical length.
- **Resident files:** count their real length.

Without backup privilege the totals are incomplete and say so; they are never presented as complete.

The same provider on the 1,000,000-file benchmark tree (below) produced a root total of 749,494,980 bytes, equal to the generator's own sum, with no failure [M].

## Step 6: link enumeration with `FindFirstFileNameW`

```powershell
out\dotnet\bin\IndexingHarness\release_win-x64\indexing-harness.exe links --root R:\fx      # elevated; raw output in out\phase0b\links.json
```

`orig.bin` has four names: `links\same\orig.bin`, `links\same\link1.bin`, `links\other\link2.bin` and `denied\link3.bin`. `FileStandardInfo` reports `NumberOfLinks = 4` [M].

| Started from | Names returned | Result |
|---|---|---|
| each of the four names | the three outside `denied`, then `FindNextFileNameW` fails with error 5 | **incomplete** [M] |
| the file ID (`OpenFileById` → `GetFinalPathNameByHandleW` → `FindFirstFileNameW`) | same three, same error | **incomplete** [M] |
| `shortnames\Long File Name Number One.bin` | one name; the 8.3 alias is not listed | complete [M] |

- Backup privilege was enabled. It does not help, because the API resolves each name to a path itself, and it cannot do that for a name whose parent directory the caller cannot open without backup semantics [A, explanation of the observed error].
- The failure is reported, not silent: the call returns an error, and the name count is below `NumberOfLinks`.
- Whether names listed *after* an inaccessible one are also lost could not be told from this case, because the inaccessible name came last [P].
- Calls took 70 to 700 µs each (one sample per row, warm) [M].
- **Against the needs of §7:** a re-query must return the complete link set of a file identity, or say that it is incomplete. `FindFirstFileNameW` alone does not meet that on a volume with directories that only SYSTEM can list, which is common on a Windows system volume [A].
- Paired with `NumberOfLinks`, it can detect that a set is incomplete, but cannot complete it.
- Candidates, not yet tested [P]:
  - `NtQueryInformationFile(FileHardLinkInformation)` on a handle opened by ID. It returns each link's parent file ID and name, which is what the index stores, with no path resolution. It is a native API documented in the driver kit.
  - `FSCTL_QUERY_FILE_LAYOUT` with a file reference filter, step 9.

## Step 7: staleness of directory-entry sizes

```powershell
out\dotnet\bin\IndexingHarness\release_win-x64\indexing-harness.exe staleness --dir R:\scratch   # elevated; raw output in out\phase0b\staleness.json
```

`a\f.bin` and `b\g.bin` are two names of one file; `a\h.bin` has one name. After each step, the size in each directory entry was compared with the size in the file record (`FileStandardInfo`) [M]:

| Step | `a\f.bin` entry / record | `b\g.bin` entry / record |
|---|---|---|
| 1 created through f (1,000 B), closed, then linked g | 1,000 / 1,000 | 1,000 / 1,000 |
| 2 appended 500 through f, closed | 1,500 / 1,500 | **1,000** / 1,500 |
| 3 appended 250 through g, closed | **1,500** / 1,750 | 1,750 / 1,750 |
| 4 appended 2,000 through f, flushed, handle open | 3,750 / 3,750 | **1,750** / 3,750 |
| 5 that handle closed | 3,750 / 3,750 | **1,750** / 3,750 |
| 6 two seconds later | 3,750 / 3,750 | **1,750** / 3,750 |
| 7 truncated to 10 through g, closed | **3,750** / 10 | 10 / 10 |
| 8, 9 new single-link `h.bin`, 3,000 B written and flushed, handle open, then closed | `h.bin` 3,000 / 3,000 both times | |

- **Hard links:** NTFS updates the size only in the directory entry of the name the change was made through. The other names keep the old size after the handle closes and two seconds later, so the staleness is not a timing lag. It lasts until something writes through that name [M].
- **Open files:** a single-link file with an open handle showed the current size after a flush. Without a flush it was not tested [P].
- **Consequence for the directory provider.** Its total for any directory holding a hard link can be wrong in either direction, until the entries are corrected from the file record. The aggregator flags it when it sees two entries of one file with different sizes, but only if both entries are inside the walked tree.
- **Correction cost.** One `OpenFileById` plus `FileStandardInfo` per file with more than one entry. That is one handle open per multi-link file, which on a Windows system volume is most of `System32` [I].

## Step 8: benchmark

Full results are in `docs/benchmarks/2026-11-29-phase0b-vm/`: raw JSON lines, environment, summary and a README. The tree had 1,040,200 entries: 1,000,000 files in 40,200 directories. Medians of five runs, virtual-machine results [M]:

| | Warm | Guest-cold |
|---|---|---|
| Directory provider, null sink, 64 KiB | 1.25 s | 7.97 s |
| .NET baseline (counts only) | 1.03 s | 7.28 s |

- Every run of every configuration saw the same 1,040,200 entries.
- Larger buffers were slower on this tree, which has small directories.
- "Guest-cold" means the VHDX was remounted before each run; the host may still have cached the file.

## Step 9: file layout provider (`FSCTL_QUERY_FILE_LAYOUT`)

Written from the structure definitions in `winioctl.h` (Windows SDK 10.0.26100.0) and Microsoft's documentation only. No code from another project was read or adapted.

- **`FileLayoutParser`:** bounds-checks every count, offset and length in the output buffer, rejects any entry whose version is not 1, and caps name and stream chains. A file entry is delivered only when all of its names and streams are valid. It has 11 unit tests, malformed and cyclic buffers included.
- **`FileLayoutProvider`:**
  - **Volume handle:** `\\.\X:` opened read-only.
  - **Request:** names, streams, and streams with no clusters allocated. No extents. Restart on the first call, then repeat until `ERROR_HANDLE_EOF`; the buffer is doubled on `ERROR_INSUFFICIENT_BUFFER`. Any other error throws `FileLayoutUnsupportedException`, so nothing partial is presented as complete.
  - **Records:** one per name, with the same identities as the directory provider. A 128-bit ID is the 64-bit file reference with zero high bits; the two providers' IDs matched on the fixture.
  - **Skipped:** DOS-only aliases, the root's own `.` name, and NTFS metadata, meaning records 0 to 15 except the root plus everything under them.
  - **Size:** the unnamed `$DATA` stream of the file record.
  - **Reparse tags:** the output has no tag field, so each reparse point is queried with `FileAttributeTagInfo`. Failed lookups are counted.

What the raw output looks like, from `indexing-harness probe` on the fixture [M]:

| Fixture file | Names | `$DATA` streams |
|---|---|---|
| `streams\ads.bin` | `ads.bin`, flags 3 | unnamed: EOF 5,000, alloc 8,192, identifier empty; named: EOF 7,000, identifier `:extra:$DATA` |
| `shortnames\Long File…` | `LONGFI~1.BIN` flags 2 (DOS only), long name flags 1 (primary) | EOF 1,500 |
| `links\same\orig.bin` | four names, each with its own parent: `orig.bin` flags 3, `link1.bin`, `link2.bin` and `denied\link3.bin` flags 0 | EOF 4,096 |
| `resident\tiny.txt` | one | EOF 100, alloc 104, flags 0xC (resident, no clusters) |
| `sparse\sparse.bin` | one | EOF 10,485,760, alloc 65,536 (4 KiB written) |
| `compressed\comp.bin` | one | EOF 1,048,576, alloc 65,536 |
| `reparse\s.bin` | one | EOF 0; also a `$REPARSE_POINT` stream (type 0xC0) |

Every call on the fixture volume returned its output in one buffer. Each file also lists `$STANDARD_INFORMATION` and `$FILE_NAME` attributes; the provider ignores them.

### Gate 2: totals

- **Fixture through the layout provider:** `compare --root R:\ --provider layout --subtree fx` matched 24 of 24 directories [M].
- **Both providers over the whole fixture volume** (`crosscheck --root R:\`): 26 of 30 folders identical [M].
  - **The other four** are the step 7 staleness folder and its ancestors, differing by exactly 3,740 bytes. The directory provider reports the stale entry for `a\f.bin` (3,750); the layout provider reports the file record (10), which is correct. The directory provider's own disagreement check flagged that file.
  - **Explained, not a defect.** Every difference comes from stale directory-entry sizes, a case where the layout provider is the more correct of the two.
- **Hard links are complete.** The layout output lists the link under the SYSTEM-only directory with its parent, which `FindFirstFileNameW` could not (step 6) [M].

### Gate 1: access, privileges and service context

| Run | Result |
|---|---|
| Volume access `FILE_READ_DATA \| FILE_READ_ATTRIBUTES \| SYNCHRONIZE` | works [M] |
| `FILE_READ_DATA \| SYNCHRONIZE` | works: this is the minimum found [M] |
| `FILE_READ_ATTRIBUTES \| SYNCHRONIZE` | fails, error 1 (`ERROR_INVALID_FUNCTION`) [M] |
| No access rights | fails, error 1 [M] |
| Elevated administrator, `SeBackupPrivilege` and `SeManageVolumePrivilege` both disabled | works, same entries as with backup enabled, on the fixture and on the guest's `C:` [M] |
| Not elevated, guest `C:` | opening `\\.\C:` for `FILE_READ_DATA` is denied (error 5) [M] |
| Not elevated, fixture VHDX volumes | **works, full listing including names under the SYSTEM-only directory** [M]. The VHDX volumes grant read access to the volume device more widely than the guest's normal system volume does, which refuses it. Test conclusions about privilege must be drawn on a normal fixed volume, not on an attached VHDX [A, cause of the different volume security not investigated] |
| LocalSystem, through a one-off scheduled task (deleted afterwards) | works on the fixture and on the guest's `C:` without backup privilege; the fixture comparison matched 24 of 24 [M] |
| ARM64, Windows 10 | not run |

- **Privileges.** `SeManageVolumePrivilege` is not needed, and backup privilege is not needed for the query itself. Backup privilege is only used for the per-file reparse tag lookups and the directory provider.
- **Security consequence [A].** Anyone who can open the volume device for `FILE_READ_DATA` can list every name on it, whatever the directory ACLs say. On a normal fixed volume that means administrators only, which matches the threat model's assumption that the indexer is privileged. On VHDX volumes attached by a user it may mean that user. This is a Windows property, not something the project adds, but it belongs in the ADR-008 threat model.

### Guest system volume (counts only)

The guest's own `C:` is not the host, and the brief's restriction applies to the host's volumes. It was read only after the fixture comparison passed, and only counts were recorded; no names were printed or saved.

- Both providers saw 545,464 entries (elevated, one run each, cache state not controlled).
- The layout provider took 1.6 s with backup enabled; the directory provider took 5.7 s.
- These single runs are not a benchmark; see gate 3.

### Gate 3: speed

Full results are in `docs/benchmarks/2026-11-29-phase0b-layout-vm/`. Whole volume `S:\` (1,040,204 entries); medians of 5 runs [M]:

| | Warm | Guest-cold |
|---|---|---|
| Layout provider, 1 MiB buffer | 2.74 s | 3.53 s |
| Directory provider, 64 KiB buffer | 1.21 s | 7.79 s |

- The layout provider is 2.3 times slower warm and 2.2 times faster guest-cold.
- Its time is CPU time, warm and cold.
- Buffer size from 64 KiB to 4 MiB did not matter.
- Both providers' totals were identical: 749,495,068 bytes.
- Gate 3 is **not shown to be met**: this is not NVMe, and host caching was not controlled.

### Re-query by file reference

`indexing-harness requery --root <volume>` uses the file-reference filter (`QUERY_FILE_LAYOUT_FILTER_TYPE_FILEID`, one inclusive range per file, holding the full 64-bit reference, sequence number included).

- **Link sets.** On the fixture, `orig.bin` came back with all 4 names and parents, including the one under the SYSTEM-only directory, the same as the full scan. The two-name staleness file also came back complete. This is the complete, ID-based link-set re-query that `FindFirstFileNameW` could not provide (step 6) [M].
- **Speed.** Warm, on the 1,000,000-file volume, files spread evenly over the MFT, medians of 5 [M]. Every request returned exactly the files asked for.

| Files | Median | Per file |
|---|---|---|
| 1 | 0.27 ms | 266 µs |
| 10 | 0.37 ms | 37 µs |
| 100 | 1.03 ms | 10 µs |
| 1,000 | 9.8 ms | 10 µs |
| 5,000 | 74 ms | 15 µs |

### Guest system volume: providers compared (counts only)

`crosscheck --root C:\ --summary-only` and `filecheck --root C:\` print and save no path or name [M]:

- **Folders:** 44,911 in both providers, 44,843 identical. 68 differ in totals, caused by 23 folders whose own bytes differ. Entry counts are identical everywhere. No failures, no orphans.
- **Hard links:** 35,253 files have more than one name, in both providers. Within the directory provider, the entries of each multi-link file agreed with each other, so on this volume no hard-linked file was stale against its other names.
- **Size differences:** 29 files, 32,132,290 bytes in total. All are single-link with no reparse point, and in every one the directory entry is **smaller** than the file record, which equals the layout value. These are files being written on a live system [A, which files was deliberately not recorded]. The directory provider would undercount them until the journal's close records trigger a re-query.
- **Reparse points:** 223 files have the reparse attribute in the file layout output but not in the directory entry, and the per-file tag query returns tag 0 for them. That is consistent with the `Wof` filter driver (present in this guest) hiding its reparse points from ordinary file APIs, as the assessment cited from wimlib [I]. Their logical sizes agree between the providers, so totals are unaffected.
  - Because the tag reads as 0, the layout provider classifies these files as "other reparse point" and counts their logical size. That is the right total, but the wrong classification.
  - A tag source that sees through the filter, such as `$Extend\$Reparse`, was not tested [P].

## Open points from steps 1 to 8

- Not in the fixture yet: volume mount point, cloud placeholder, other reparse tags (deduplication, WOF), a directory with 500,000 entries, a moved directory during the walk, and churn during enumeration.
- Whether names after an inaccessible link are also lost by `FindNextFileNameW`.
- Whether `FileHardLinkInformation` gives complete link sets under `denied`.
- Open-handle staleness without a flush.
- File layout provider (step 9): built and run; see above. Still open: ARM64, Windows 10, physical NVMe and HDD, reparse tags hidden by the `Wof` filter, transacted or deleting files, and the per-file USN (extra info was not requested).
- Benchmarks on the reference hardware (physical NVMe), a device-cold run, a real Windows system volume, a 5 to 10 million object volume, SATA SSD and HDD: not run. A run on host hardware needs separate approval (decision of 2026-11-29).

## Assessment open questions (`Initial NTFS Indexing Architecture Assessment.md`, "Open questions for the proof of concept")

| Question | Answer from this session |
|---|---|
| Does option 4 need `SeManageVolumePrivilege`, and the minimum access mask? | **No.** It works with `SeManageVolumePrivilege` and `SeBackupPrivilege` disabled, from an elevated administrator and from LocalSystem. Minimum volume access found: `FILE_READ_DATA \| SYNCHRONIZE`; without `FILE_READ_DATA` it fails with error 1 [M] |
| Does option 4 work from an ARM64 process? | Not tested; no ARM64 hardware |
| Does option 4's `AllocationSize` reflect real clusters for sparse, compressed and WOF files? | Sparse: 65,536 bytes for a 10 MiB file with 4 KiB written. Compressed: 65,536 bytes for 1 MiB of repeated bytes. Both are plausible values for the actual allocation, but neither was checked against an independent reference. Resident: the attribute size (104 for 100 bytes), not 0. WOF: not tested [M] |
| Cheapest source of reparse tags? | For option 2 the question does not arise: `FILE_ID_EXTD_DIR_INFO` carries the tag [M, the fixture's junction, directory link and file link were classified correctly]. For option 4, the output has no tag, so each reparse file is queried individually (`FileAttributeTagInfo`). That query returns tag 0 for files whose reparse point the `Wof` filter hides (223 on the guest system volume). The reparse index was not tested [M] |
| Is option 4's per-file USN reliable enough to skip re-queries? | Not tested (extra info not requested) |
| How fast is a file-reference-filtered query for scattered files? | Warm, 1,000,000-file volume: 9.8 ms for 1,000 files, 74 ms for 5,000 (10–15 µs per file); every requested file returned with its complete link set [M] |
| Does option 4 return consistent records for transacted or deleting files? | Not tested |
| How stale are directory-entry sizes in practice? | Fixture: a hard-linked file's other names stay stale indefinitely (step 7). Guest system volume, at one moment: 29 single-link files (32 MB) had directory entries smaller than their file record; no multi-link file disagreed with itself [M] |
| Does `FSCTL_ENUM_USN_DATA` return one name or all names? | Not tested (option rejected; low priority) |
| Does the hard-link change record identify the affected parent? | Not tested (journal reading is Phase 2) |
| .NET service working set at idle? | Not tested (no service yet). The enumeration harness peaked at 31–38 MB working set with a null or counting sink [M] |
