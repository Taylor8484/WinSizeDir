# Initial NTFS Indexing: Architecture Assessment

Nov 28, 2026 · @Taylor Pike

## Verdict

Keep `FSCTL_QUERY_FILE_LAYOUT` as the primary initial-indexing provider, but only behind three proof-of-concept gates. Build the documented directory enumerator (`FileIdExtdDirectoryInfo`) first, as the fallback and as the correctness oracle. Reject standard .NET enumeration, USN enumeration, per-record retrieval and raw MFT parsing for version 1.

The provisional recommendation survives, with four challenges:

- **Its support status is weaker than it looks.** Microsoft documents the control code only in the driver kit, called through `ZwFsControlFile`, with header `ntifs.h` ([control code page](https://learn.microsoft.com/en-us/windows-hardware/drivers/ifs/fsctl-query-file-layout)). The real evidence that it works from user mode is wimlib, which has shipped it since 2018.
- **The simple alternative is faster than assumed.** One July 2026 measurement lists directories with `FileIdExtdDirectoryInfo` at 1.93 µs per entry on warm NVMe ([camembert dossier](https://github.com/Haibread/camembert/blob/main/docs/design/windows-nlink-dossier.md)). That is about 2 s per million entries before database work.
- **Hard links move the totals more than the provider does.** The same measurement found 91.9% of System32 files have more than one link. The proposed per-entry rule counts those bytes once in System32 and again in WinSxS.
- **File names are probably unnecessary.** Folder sizes need directory names plus per-file sizes keyed by file reference. Dropping file names shrinks the database several-fold.

One issue outside this review may dominate. I found no supported shell extension point that puts folder sizes in Explorer's own Size column; the known working approach hooks Explorer internals. Confirm the integration design before investing further in the indexer.

### Gates for the primary provider

1. It runs from the service account on Windows 11 x64 and ARM64 (and Windows 10 22H2 if supported) with a read-only volume handle.
2. Its totals match the directory enumerator on the test volumes, under the accounting rules below.
3. It is at least 2x faster than the directory enumerator cold-cache on NVMe, or 5x on a hard disk. Otherwise ship the directory enumerator alone.

### Evidence labels used below

| Label | Meaning |
| --- | --- |
| **\[D\]** | Documented by Microsoft |
| **\[I\]** | Verified in an existing implementation or a published measurement |
| **\[A\]** | Reasonable engineering assumption |
| **\[E\]** | Unverified performance estimate |
| **\[P\]** | Needs proof-of-concept testing |

## Comparison matrix

Only options 2 and 4 return both sizes and a stable file ID in bulk through a Microsoft-documented structure. Time figures are for one million files on NVMe and are unverified estimates unless marked.

| Option | Sizes without opening files | File ID and parent | All hard-link names | Reparse tag | Support status | Enumeration time | Verdict |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 1. .NET enumeration | Logical only | No ID; parent implied by the walk | Links look like unrelated files | Attribute flag only | Supported .NET API | 3–10 s warm, plus 45 µs or more per file for IDs | Baseline only |
| 2. `FileIdExtdDirectoryInfo` | Logical and allocated, from the directory entry | 128-bit ID; parent is the open directory | Each link is an entry with the same ID; no link count | Yes | Documented Win32 | About 2 s warm (measured elsewhere); cold unmeasured | Fallback |
| 3. `FSCTL_ENUM_USN_DATA` | None | Reference and parent reference | One name per record (untested) | Attribute flag only | Documented Win32 | 1–3 s, then 10–45 s to fetch sizes | Reject |
| 4. `FSCTL_QUERY_FILE_LAYOUT` | Logical and allocated, per stream | Reference per file; parent per name | Yes, each with its parent | Flag and reparse stream; tag value needs a second source | Driver-kit documentation; structures in SDK metadata | 3–15 s | Primary, gated |
| 5. `FSCTL_GET_NTFS_FILE_RECORD` | Yes, after parsing raw records | Yes, after parsing | Yes, after parsing | Yes, after parsing | Documented Win32; one record per call | 5–20 s | Reject |
| 6. Raw MFT | Yes, after parsing raw records | Yes, after parsing | Yes, after parsing | Yes, after parsing | No API contract; on-disk format | 1–5 s | Reject for v1 |

All of options 3 to 6 need an elevated volume handle. Option 2 needs backup privilege to see every directory. C# feasibility is good for options 1 to 4 (P/Invoke plus span-based buffer parsing) and poor for 5 and 6, which need a full NTFS attribute parser.

## Findings by option

### Option 1: standard .NET enumeration

It cannot meet the identity or hard-link requirements, so it is a benchmark baseline only.

- **\[D\]** `FileSystemEntry` exposes name, attributes, timestamps and `Length`. It exposes no file ID, allocated size or reparse tag ([API reference](https://learn.microsoft.com/en-us/dotnet/api/system.io.enumeration.filesystementry)).
- **\[A\]** The enumerator reads directories in bulk through `NtQueryDirectoryFile`. I did not re-open the runtime source for this review.
- **\[I\]** Getting an ID or link count means opening each file. That costs 45–52 µs per file, and more than 8 threads made it slower ([camembert dossier](https://github.com/Haibread/camembert/blob/main/docs/design/windows-nlink-dossier.md)).
- **\[A\]** Inaccessible directories are skipped or throw unless the service enables backup privilege and manages its own handles.

### Option 2: bulk directory enumeration

`GetFileInformationByHandleEx` with `FileIdExtdDirectoryInfo` is the right fallback: documented, simple and complete enough.

- **\[D\]** Each entry carries name, `EndOfFile`, `AllocationSize`, attributes, reparse tag and a 128-bit file ID. No file is opened ([structure](https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-file_id_extd_dir_info)).
- **\[D\]** Documentation quirk: the Win32 page lists no supported client version, while the driver-kit twin lists Windows 8.1. **\[I\]** It works on Windows 11 build 26200.
- **\[I\]** Measured 1.93 µs per entry, and 200,001 files in 166 ms end to end. Single thread, warm cache, NVMe, Defender on.
- **\[I\]** No directory information class carries the link count. Each hard link appears as its own entry with the same file ID, so de-duplicate by ID.
- **\[A\]** Sizes come from the directory index copy, which NTFS updates lazily. For a hard-linked file, entries other than the one last written through can be stale. Microsoft says the related full-directory data comes from the directory entry ([FILE\_FULL\_DIR\_INFO](https://learn.microsoft.com/en-us/windows/desktop/api/winbase/ns-winbase-file_full_dir_info)). **\[P\]** Quantify the staleness.
- **\[A\]** Open directories with `FILE_FLAG_BACKUP_SEMANTICS` and backup privilege enabled to bypass access control lists.
- `FindFirstFileEx` with `FIND_FIRST_EX_LARGE_FETCH` returns no file ID or allocated size. `NtQueryDirectoryFileEx` adds nothing this project needs over the Win32 call. Stay on documented Win32.
- **\[A\]** Weakness: it walks the tree. Cold-cache cost is at least one random read per directory, and a directory moved during the walk can be missed.
- **\[E\]** It may be within 2–3x of volume-level methods on warm NVMe. It will not be on a cold cache or a hard disk.

### Option 3: USN-based enumeration

This suits filename search engines, which need names and not sizes. Reject it for indexing, and keep `FSCTL_READ_USN_JOURNAL` for monitoring.

- **\[D\]** It returns USN records: file reference, parent reference, name and attributes. There is no size field ([FSCTL\_ENUM\_USN\_DATA](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-fsctl_enum_usn_data), [USN\_RECORD\_V3](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ns-winioctl-usn_record_v3)).
- **\[D\]** `MFT_ENUM_DATA_V1` with `MaxMajorVersion` 3 allows V3 records with 128-bit IDs. Its page describes it as for ReFS and lists no supported client ([structure](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ns-winioctl-mft_enum_data_v1)). V0 with V2 records is enough for NTFS.
- **\[I\]** It fails without elevation.
- **\[I\]** No batch size query exists. `OpenFileById` plus a handle query costs 45 µs or more per file. The best measured rate was about 10 s per million files at 8 threads.
- **\[P\]** Assume one name per record, so hard-link sets are incomplete until tested.

### Option 4: bulk file layout queries

It returns everything the index needs except reparse tag values, in MFT order, without a parser for on-disk structures.

- **\[D\]** Minimum client is Windows 8 for the structures and Windows 8.1 Update for the control code. ReFS is not supported.
- **\[I\]** The structures are also in the Win32 metadata (`Windows.Win32.System.Ioctl`), so `DeviceIoControl` and CsWin32 can use them ([FILE\_LAYOUT\_ENTRY](https://microsoft.github.io/windows-docs-rs/doc/windows/Win32/System/Ioctl/struct.FILE_LAYOUT_ENTRY.html)).
- **\[D\]** Inclusion flags select names, streams, extents and extra info. Filters select cluster ranges or, from Windows 10 1809, file reference ranges ([input structure](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntifs/ns-ntifs-_query_file_layout_input)).
- **\[I\]** Per file: 64-bit file reference and attributes. Per name: parent file reference, name and flags. Per stream: `EndOfFile`, `AllocationSize`, attribute type and stream name. Extra info: timestamps, security ID and last USN.
- **\[D\]** Resident data: set `QUERY_FILE_LAYOUT_INCLUDE_STREAMS_WITH_NO_CLUSTERS_ALLOCATED`, or small files stored inside the MFT record return no data stream.
- **\[I\]** Hard links: every name is returned with its own parent. wimlib builds its whole directory tree from these names.
- **\[I\]** Alternate data streams: each named `$DATA` stream is a separate entry.
- **\[P\]** Sparse and compressed files: confirm `AllocationSize` reflects clusters actually allocated.
- **\[A\]** Reparse points: the attribute flag and the reparse stream are visible, but no tag field exists in the output. **\[D\]** Tags can be read in bulk from `\$Extend\$Reparse` with the `FileReparsePointInformation` class ([NtQueryDirectoryFileEx](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntifs/nf-ntifs-ntquerydirectoryfileex)), a native interface. **\[P\]** Or query the few reparse files individually.
- **\[I\]** wimlib notes this call sees reparse points that a common WOF filter driver hides from normal file APIs.
- **\[D\]** Paging: set `QUERY_FILE_LAYOUT_RESTART` on the first call, then repeat until `STATUS_END_OF_FILE`. Grow the buffer on `STATUS_BUFFER_TOO_SMALL`. Each call's output can be consumed immediately.
- **\[A\]** Iterator and filter state are cached against the volume handle. Use a dedicated handle per enumeration.
- **\[A\]** It is not a snapshot; each record is read at a different moment. **\[P\]** The per-file USN may serve as a version stamp for reconciliation.
- **\[P\]** The file reference filter should support targeted re-queries and resumable scans. Measure the cost of the restart each filter change requires.
- **\[I\]** It fails without elevation. wimlib opens the volume root with `FILE_READ_DATA | FILE_READ_ATTRIBUTES` and no write access. **\[P\]** Test whether `SeManageVolumePrivilege` must be enabled.
- **\[I\]** wimlib falls back to a recursive scan on `STATUS_INVALID_DEVICE_REQUEST`, `STATUS_NOT_SUPPORTED` or `STATUS_INVALID_PARAMETER`. Copy that behaviour.
- **\[I\]** C# trap: `FILE_LAYOUT_INFO_ENTRY` has 4 bytes of padding after `FileAttributes` ([wimlib forum](https://wimlib.net/forums/viewtopic.php?p=1220)).
- **\[I\]** The only public timing: one wimlib user saw the pre-archive scan fall from 1 min 53 s to 23 s, file count unstated.
- **\[D\]** Microsoft publishes no statement of user-mode support. **\[A\]** Risk is moderate: the call has been in-box since Windows 8 and its structures carry a version field.
- **\[P\]** ARM64 is untested; no architecture-specific layout is expected.

### Option 5: individual file record retrieval

Option 4 returns the same facts without a parser, so this option has no role.

- **\[D\]** One record per call. A request for a free record returns the next lower in-use record. Multi-record files need one call per record. ReFS is not supported ([FSCTL\_GET\_NTFS\_FILE\_RECORD](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-fsctl_get_ntfs_file_record)).
- **\[A\]** It needs the same attribute parsing as raw MFT reading: attribute lists, extension records, file names and data headers.
- **\[A\]** Its one advantage over raw reads is that NTFS serves the record, so no MFT run discovery is needed and cached state is visible.

### Option 6: direct raw MFT reading

It is the fastest method and the most expensive to own. The gain over option 4 is a few seconds on a one-time job.

- **\[I\]** WizTree, WinDirStat 2.x, MFTLib and NtfsReader all read the MFT directly.
- **\[A\]** Required work: boot sector, MFT record 0, fragmented MFT data runs, update sequence fixups, attribute lists and extension records, one `$FILE_NAME` per link, `$DATA` size fields including the compressed allocation, and `$REPARSE_POINT`.
- **\[I\]** Maintenance evidence: WinDirStat 2.7.0 corrected accelerated scanning on Linux-created NTFS volumes. WinBlaze's fuzzing found an overflow in its data-run decoder.
- **\[A\]** A parser bug in a LocalSystem service that reads attacker-supplied volumes is a privilege-escalation risk.
- **\[A\]** Raw reads bypass the file system cache, so on-disk records can lag live state.
- **\[E\]** Records are typically 1 KB, so a million records is about 1 GB of sequential reading.

## Open-source implementations

wimlib is the reference for option 4. Read the copyleft projects for behaviour and check licences before reusing any code.

| Project | Relevant to | What to take from it |
| --- | --- | --- |
| [wimlib `win32_capture.c`](https://grok.dragonflybsd.org/xref/dports/sysutils/wimlib/wimlib-1.13.0/src/win32_capture.c) | Option 4 | Flag set, buffer doubling from 32 KB, name validation, parent linking, special-file skipping, fallback conditions |
| [wimlib forum thread](https://wimlib.net/forums/viewtopic.php?p=1220) | Option 4 in C# | Structure padding trap; fallback behaviour fixed in 1.13.3 |
| [camembert link-count dossier](https://github.com/Haibread/camembert/blob/main/docs/design/windows-nlink-dossier.md) | Options 1 to 4 | Per-entry and per-open costs, thread scaling, elevation results, hard-link density |
| [WinDirStat](https://www.neowin.net/software/windirstat-270/) | Option 6 | Direct MFT scanning with hard-link tracking since 2.2.0; source not opened in this review |
| [MFTLib](https://www.nuget.org/packages/mftlib) | Option 6 | C# API over a native C++ raw-volume core |
| [NtfsReader .NET](https://sourceforge.net/projects/ntfsreader/) | Option 6 | Pure C# MFT reader, LGPL |
| [ntfs-reader (Rust)](https://docs.rs/crate/ntfs-reader/0.4.5) | Option 6, USN | MFT scan plus journal reader, MIT or Apache-2.0 |
| [WinBlaze](https://github.com/marksmayo/WinBlaze/releases) | Option 6 risk | Fuzzing of MFT parsers and fallback to a directory walk on corrupt input |
| [Windhawk "Better file sizes" mod](https://windowsforum.com/news/enable-folder-sizes-in-windows-explorer-with-windhawk-and-everything.399122/) | Explorer integration | Intercepts Explorer's Size request for folders; depends on Everything for fast sizes |

## Initialization and USN reconciliation

The proposed procedure is sound with three changes: aggregate after reconciliation, reconcile by re-reading current state instead of applying deltas, and publish a conservative checkpoint.

### Recommended procedure

1. Open the volume read-only. Read the volume serial number and query the journal. Record the journal ID and next USN as U0.
2. If no journal exists, stop and tell the administrator. Creating one changes the volume.
3. Create a disposable staging database.
4. Enumerate. Write one file row per file reference and one link row per name. Upsert by file reference, so a record seen twice cannot duplicate.
5. Read the journal from U0 to its current end, U1. Collect the set of touched file references. Ignore the reason details.
6. Re-query each touched reference for its current state. Not found, or a sequence mismatch, deletes its rows. Found replaces its file row and its whole link set.
7. Repeat steps 5 and 6 from U1 until a pass touches few files, or three passes have run.
8. Confirm the journal ID is unchanged and no read returned `ERROR_JOURNAL_ENTRY_DELETED`. On failure, discard the staging database and restart.
9. Aggregate in memory from the deepest directories upward, and write directory totals.
10. Store the checkpoint: journal ID, volume serial and the USN at which the last pass started.
11. Publish with an atomic switch, then start monitoring from the checkpoint. The first batch replays the last pass harmlessly.

### Correctness model

- **Identity.** The key is the full 64-bit file reference, which includes the sequence number. A unique index on the record-number part makes a reused record evict its predecessor.
- **Single attribution.** Every byte reaches a directory through exactly one link row. A directory total is the sum over link rows beneath it.
- **State-based and idempotent.** The journal says which file to look at, never how much it changed. **\[D\]** USN records carry no sizes, so this is the only safe design.
- **Atomic deltas.** In steady state, delta equals new state minus stored state. Write it in the same transaction as the ancestor updates.
- **Invariant.** Every stored file state was sampled at or after the checkpoint, and every later change has a journal record after the checkpoint. Replay therefore converges.
- **\[D\]** A journal that was stopped, deleted or re-created gets a new ID, and reads with the old ID fail ([READ\_USN\_JOURNAL\_DATA](https://learn.microsoft.com/windows/win32/api/winioctl/ns-winioctl-read_usn_journal_data_v1)).

### Race conditions

| Scenario | Outcome |
| --- | --- |
| File created during enumeration | Seen by the scan, by a journal record, or both; the upsert makes both safe |
| File deleted before metadata retrieval | Re-query fails and its rows are deleted |
| File resized many times | One re-query reads the final size; intermediate values are never used |
| File renamed or moved | Its link rows are replaced on re-query |
| Directory tree moved, MFT-order provider | Only the directory's own link row changes; descendants are keyed by parent reference |
| Directory tree moved, tree-walk provider | Descendants may never be visited; any directory rename during the scan forces a re-enumeration of that subtree |
| Reused file identifier | The sequence number differs, so it is a new key; the old row is evicted |
| Hard link created or removed | The whole link set is replaced on re-query |
| Journal rollover or reset | Step 8 restarts the build; after two failures, report that the journal is too small |
| Service interrupted | Staging is discarded, any published index is untouched, and the build restarts |
| Continuous change during reconciliation | Passes are bounded; the index publishes and the monitor keeps converging |

**\[A\]** A file held open for writing can report a lagging size. **\[D\]** NTFS writes a final record with `USN_REASON_CLOSE` when the handle closes, so re-query on close records.

**\[P\]** With the tree-walk provider, moved subtrees are the main correctness hazard. Test it directly.

## Folder size accounting rules

Count the logical size of each file's unnamed data stream once per directory entry, and never traverse a reparse point. Store allocated size and link count from day one, so other modes need no rescan.

| Case | Rule | Reason |
| --- | --- | --- |
| Logical size | `EndOfFile` of the unnamed `$DATA` stream | Matches the Size value users expect |
| Allocated size | Sum of `AllocationSize` over all streams, stored separately | Covers compression, sparse files and named streams |
| Hard links | Count per name in every directory that holds a link; store the link count | Simple and local; a later mode can count once per file |
| Directories themselves | Contribute zero | Their index allocation is file system overhead |
| Junctions and symbolic links | Contribute zero and are never followed | Prevents double counting and cycles |
| Volume mount points | Contribute zero; the target volume has its own index | One index per volume |
| Alternate data streams | Excluded from logical size, included in allocated size | Keeps logical size comparable with Explorer |
| Cloud placeholders | Logical is the full size; allocated is what is on disk | Never open file data, so nothing is hydrated |
| NTFS-compressed and sparse files | Logical is uncompressed; allocated is actual clusters | **\[P\]** Verify per provider |
| Resident files | Logical is the real size; allocated is zero | Data lives inside the MFT record |
| NTFS metadata files | Excluded from the tree; reported as one volume-level figure | Records 0 to 15 except the root, as wimlib does |
| Inaccessible files | Always counted by the indexer | Disclosure is decided at query time |

Provider support differs in three places:

- **Hard links.** Option 4 lists every name of a file together. Option 2 sees each link separately and must group by file ID.
- **Named streams.** Option 4 returns them. Option 2 does not, so its allocated totals omit them. **\[A\]** That includes WOF-compressed system files, whose compressed data lives in a named stream.
- **Freshness.** Option 4 reads the file record. Option 2 reads the directory entry copy, which can lag.

**\[I\]** The hard-link rule matters on system volumes: 91.9% of System32 files have more than one link. Per-name totals for `C:\Windows` will exceed the space it occupies. State this in the user documentation.

## Security and privileges

The indexer bypasses file permissions by design, so the query path must re-impose them. That is the main security work, more than the choice of provider.

- **Elevation is unavoidable.** **\[I\]** Options 3 and 4 fail from a non-elevated process, and opening the volume for read is denied.
- **Service account.** **\[A\]** Run as LocalSystem with the required-privileges list cut to `SeBackupPrivilege` and `SeChangeNotifyPrivilege`. Add `SeManageVolumePrivilege` only if testing shows option 4 needs it. **\[P\]** Test whether a dedicated service account can open the volume instead.
- **Read-only volume access.** Request only read data and read attributes, with full sharing. Never request write access, lock or dismount.
- **Control code allowlist.** Issue only the query, enumerate and journal-read codes. Do not create, resize or delete the journal automatically.
- **Database protection.** Restrict the database directory to SYSTEM and Administrators. It holds every directory name and size on the volume.
- **Folder-size disclosure.** Impersonate the pipe client and answer only for directories that client can list. Cache the decision per logon session and directory.
- **Subtree leakage.** A total includes bytes in subfolders the caller cannot open. Decide whether that is acceptable, and document it.
- **Pipe hardening.** Reject remote clients, cap message sizes, validate every field, and time out. The in-process DLL must never block Explorer's UI thread.
- **Parser exposure.** Options 5 and 6 parse on-disk bytes that an attacker can craft on a removable drive. **\[A\]** Option 4's output comes from the file system driver, but still bounds-check every offset.
- **Removable volumes.** Index fixed volumes only by default.
- **Inaccessible files.** Volume-level providers see every file. The directory provider needs backup privilege, or it silently undercounts.

## Performance targets

The timing targets look achievable on the reference system. The memory target is the one at risk, and the size targets should be stated per million files. All assessments are **\[E\]** unless marked.

| Metric | Target | Assessment | Suggested change |
| --- | --- | --- | --- |
| Metadata enumeration | Under 15 s | Plausible for options 2 and 4 on NVMe | Add a separate cold-cache target |
| SQLite population | Under 20 s | Realistic with one prepared statement, large transactions and indexes built after loading | Keep |
| Folder size aggregation | Under 5 s | Under 1 s if done in memory over arrays, not in SQL | Tighten to 2 s |
| Complete initial indexing | Under 60 s | Realistic on NVMe | Keep; state per million files |
| Persistent database size | Under 250 MB | Easy if file names are dropped; tight at 5–10 million files with names | 100 MB per million files |
| Steady-state memory | Under 50 MB | At risk for a .NET service with SQLite and a cache | Keep, and add a peak target of 400 MB per million files during indexing |
| Idle CPU | Near 0% | Achievable with a blocking journal read and batched updates | Keep |
| Cached folder lookup | Under 5 ms | Easy; a pipe round trip and an indexed read are far below this | Add a batch call for a whole folder listing |

Other hardware and scale:

- **SATA SSD.** Expect the same shape with slower cold reads. The targets should hold for option 4.
- **Hard disks.** Option 4 reads the MFT largely sequentially. Option 2 pays at least one seek per directory, so a cold first index could take many minutes.
- **Five to ten million files.** Expect roughly linear scaling: minutes, not seconds. Peak memory and database size become the constraints.
- **Concurrent activity.** It adds reconciliation passes, not enumeration time. Cap the passes, as the procedure does.

**\[I\]** Do not parallelise per-file opens. Measured throughput fell beyond 8 threads.

**\[A\]** Storage layout: keep names for directories only. Key files by file reference with parent, logical size and allocated size. Keep link rows only for files with more than one name.

## Provider abstraction

The abstraction is appropriate, but build two providers, not five. Make it a push interface over stack-only records, so providers hand out views of their own buffers and allocate nothing per file.

```csharp
public readonly ref struct FsRecord
{
    public ulong FileReference { get; init; }      // includes sequence number
    public ulong ParentReference { get; init; }
    public ReadOnlySpan<char> Name { get; init; }  // view into the provider buffer
    public uint Attributes { get; init; }
    public uint ReparseTag { get; init; }          // 0 when unknown
    public long LogicalSize { get; init; }
    public long AllocatedSize { get; init; }
    public long Usn { get; init; }                 // 0 when the provider has none
    public RecordFlags Flags { get; init; }        // IsDirectory, MoreLinksFollow, ...
}

public interface IIndexSink
{
    void OnRecord(in FsRecord record);             // one call per (file, name) pair
}

public interface IVolumeEnumerator
{
    ProviderCapabilities Capabilities { get; }
    void Enumerate(SafeFileHandle volume, IIndexSink sink, CancellationToken ct);
    void Requery(ReadOnlySpan<ulong> fileReferences, IIndexSink sink);
}
```

- **One record per name.** A file with three hard links produces three records with the same file reference.
- **Capabilities, not subclasses.** Flags tell the pipeline whether link sets are complete, whether sizes come from the file record, whether named streams are included, and whether the order is by MFT or by tree.
- **The pipeline reacts to capabilities.** A tree-order provider turns on subtree rescans for moved directories. An incomplete link set turns on grouping by file ID.
- **`Requery` serves reconciliation.** Option 4 implements it with the file reference filter. Option 2 implements it with `OpenFileById`.
- **No `IEnumerable` or `IAsyncEnumerable` of objects.** A million heap records and strings would dominate both time and memory.
- **Synchronous enumeration on a dedicated thread.** The control codes block, and async wrappers add cost without benefit.
- **The sink owns batching.** It copies what it keeps into pooled arrays and commits a transaction every 50,000 to 100,000 rows.

## Benchmarking methodology

Measure options 1, 2 and 4 through the same sink on the same volumes, cold and warm, and compare their totals as well as their times.

- **Volumes.** A synthetic tree of one million files and about 40,000 directories. A real Windows 11 system volume. A five to ten million file volume. One SATA SSD and one hard disk.
- **Synthetic content.** Include hard links, junctions, symbolic links, sparse files, compressed files, named streams, resident files, cloud placeholders, very long paths and one directory with 500,000 entries.
- **Cache state.** Cold means after a reboot, or after a dismount on a data volume. Warm means the second consecutive run. Report both.
- **Phases.** Time enumeration with a null sink, then database population, then aggregation, then reconciliation. Never report only the total.
- **Metrics.** Wall time, CPU time, peak working set, managed allocations, bytes read, control-code call count, and records per second.
- **Parameters.** Buffer sizes from 64 KB to 4 MB for option 4. One, two and four directory threads for option 2.
- **Environment.** Defender real-time protection on, as users run it. Record the Windows build, file system filter list and drive model.
- **Repetitions.** At least five runs each. Report the median and the spread.
- **Correctness oracle.** Compare per-directory totals between providers and against a privileged recursive walk. Explain every difference with an accounting rule, or treat it as a bug.
- **Churn test.** Run a workload that creates, resizes, renames, links and deletes files, and moves directory trees, during the build. Then quiesce and compare with a fresh build.
- **Steady state.** Measure idle CPU, memory after one hour, and update latency from file close to index change.
- **Publication.** Commit the harness and raw results to the repository, so every claim in this document can be replaced by a measurement.

## Proof-of-concept plan

Build the fallback first, because it is needed in every outcome and becomes the oracle for everything after it. Phase 0 can stop the project, so run it in parallel.

1. **Phase 0: Explorer integration spike.** Prove that a folder size can be shown in the native Size column, and by what mechanism. If it needs hooking, decide whether that is acceptable.
2. **Phase 1: harness and baseline.** Console tool with the sink interface, a null sink and a counting sink. Add option 1 as the baseline.
3. **Phase 2: directory provider.** `FileIdExtdDirectoryInfo` with backup privilege, reparse handling and grouping by file ID. Measure cold and warm.
4. **Phase 3: file layout provider.** Port wimlib's call sequence to C#. Parse names, streams and extra info with bounds checks. Skip metadata records.
5. **Phase 4: gate review.** Run the three gates from the verdict. Resolve the open questions on privilege, reparse tags, allocation sizes, ARM64 and the file reference filter.
6. **Phase 5: staging database.** Batched load, in-memory aggregation and atomic publish. Compare database size with and without file names.
7. **Phase 6: reconciliation.** Journal reading, the re-query loop and the checkpoint. Run the churn test.
8. **Phase 7: decision.** Update the decision record with measured numbers. Drop the primary provider if it failed a gate.

Phases 1 to 4 need no service, pipe or database. Run them as an elevated console program.

## Risks and open questions

The largest risk is outside the indexer: whether Explorer's native Size column can be fed at all without hooking.

### Risks

- **Explorer integration.** The only working precedent found intercepts Explorer's internal Size request. Such hooks can break with Windows updates.
- **Support status of option 4.** Microsoft could change or restrict the control code. The fallback and the provider interface contain that risk.
- **Thin evidence for option 4.** One mature user-mode implementation and no published benchmark. Every time estimate for it here is unverified.
- **Directory entry staleness.** Option 2 can report old sizes for hard-linked or open files until reconciliation touches them.
- **Hard-link semantics.** Per-name counting inflates system folders. Users may read this as a bug.
- **Memory target.** A .NET service with SQLite may not hold 50 MB. Native AOT and a small cache are the likely levers.
- **Journal capacity.** A small journal on a busy volume can wrap during a long first index, forcing restarts.
- **Volumes without a journal.** Data volumes may have none. The service should not create one silently.
- **Privacy.** Aggregate sizes reveal information about folders a user cannot open.
- **Non-NTFS volumes.** ReFS does not support options 4 and 5. Only the directory provider extends beyond NTFS.

### Open questions for the proof of concept

- [ ] Does option 4 need `SeManageVolumePrivilege`, and which access mask is the minimum?
- [ ] Does option 4 work from an ARM64 process, with identical structure layouts?
- [ ] Does `AllocationSize` in option 4 reflect real clusters for sparse, compressed and WOF-compressed files?
- [ ] What is the cheapest source of reparse tags: the reparse index or per-file queries?
- [ ] Is the per-file USN in option 4 reliable enough to skip re-queries during reconciliation?
- [ ] How fast is a file-reference-filtered query for a few thousand scattered files?
- [ ] Does option 4 return consistent records for files under transactions or being deleted?
- [ ] How stale are directory-entry sizes in practice on a system volume?
- [ ] Does `FSCTL_ENUM_USN_DATA` return one name or all names for hard-linked files? Low priority, since the option is rejected.
- [ ] Does the hard-link change record identify the affected parent directory?
- [ ] What does the .NET service's working set measure at idle, with and without Native AOT?

## Architecture Decision Record

**ADR-001: Initial NTFS indexing mechanism.** Status: proposed, pending the proof-of-concept gates. Date: 28 November 2026.

### Context

The service needs file reference, parent, sizes, attributes, link relationships and reparse identification for every object on an NTFS volume. It must get them quickly, read-only, without a kernel driver, and from C# on .NET 10. Six mechanisms were assessed.

### Decision

1. Use `FSCTL_QUERY_FILE_LAYOUT` as the primary provider, subject to the three gates in the verdict.
2. Use `GetFileInformationByHandleEx` with `FileIdExtdDirectoryInfo` as the fallback provider. Build it first.
3. Select the provider per volume at run time. Fall back when the primary returns an unsupported or invalid-request status.
4. Do not build USN enumeration, per-record retrieval or raw MFT providers in version 1.
5. Reconcile by re-reading current state for every file reference the journal names. Never derive sizes from journal records.
6. Aggregate after reconciliation, and publish with a conservative checkpoint.
7. Count logical size per directory entry, never traverse reparse points, and store allocated size and link count.
8. Store names for directories only, unless a later feature needs file names.

### Consequences

- **Positive.** No on-disk format parser runs in a privileged service. Both providers return documented structures. The fallback covers future non-NTFS volumes.
- **Positive.** The index converges under concurrent change without a snapshot.
- **Negative.** The primary depends on an interface Microsoft documents only for drivers.
- **Negative.** Two providers must be kept in agreement, which the benchmark oracle enforces.
- **Negative.** First indexing on hard disks through the fallback may take minutes.
- **Accepted.** Raw MFT speed is given up. Revisit only if the primary fails a gate and the fallback misses the targets.

### Alternatives rejected

| Alternative | Reason |
| --- | --- |
| Standard .NET enumeration | No file ID, allocated size or reparse tag |
| USN enumeration | No sizes; per-file opens cost 45 µs or more each |
| Individual file record retrieval | One call per record, and a full attribute parser |
| Raw MFT reading | Highest maintenance and security cost for a gain of seconds |

## Sources

Read in full: the Microsoft pages for the file layout control code and its input structure, FILE\_ID\_EXTD\_DIR\_INFO, FSCTL\_ENUM\_USN\_DATA, FSCTL\_GET\_NTFS\_FILE\_RECORD, USN\_RECORD\_V3 and MFT\_ENUM\_DATA\_V1; the wimlib source and forum thread; the camembert dossier; and the FILE\_LAYOUT\_ENTRY definition. Every other link, inline or below, was seen as a search excerpt only:

- [QUERY\_FILE\_LAYOUT\_OUTPUT](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntifs/ns-ntifs-_query_file_layout_output), [STREAM\_LAYOUT\_ENTRY](https://microsoft.github.io/windows-docs-rs/doc/windows/Win32/System/Ioctl/struct.STREAM_LAYOUT_ENTRY.html) and [FILE\_LAYOUT\_NAME\_ENTRY](https://microsoft.github.io/windows-docs-rs/doc/windows/Win32/System/Ioctl/struct.FILE_LAYOUT_NAME_ENTRY.html)
- [WinDirStat release history](https://malwaretips.com/threads/windirstat-updates-thread.133269/) for the MFT scanning and hard-link tracking entries
- [Voidtools forum thread](https://www.voidtools.com/forum/viewtopic.php?p=71497) on the Explorer folder-size mod

Not opened, and relied on from memory: the .NET runtime enumerator source, the WinDirStat source and the Windhawk mod source. Claims that depend on them are labelled **\[A\]**.
