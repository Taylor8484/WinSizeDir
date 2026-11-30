# SPEC section 5: Initial indexing (ADR-001)

Part of the FolderSize specification. `SPEC.md` holds scope, the decision register and the map of all sections. Section numbers are kept so cross-references such as "see §10" still work.

## 5. Initial indexing (ADR-001)

The independent assessment dated 2026-11-28 supports two providers. Implement the documented fallback first as the correctness baseline; the accelerated provider is not a release requirement if the baseline meets user goals.

| Approach | Disposition | Reason |
|---|---|---|
| Optimized .NET enumeration (`FileSystemEnumerator`, etc.) | Benchmark only | Easy baseline; does not supply all identity/allocation metadata in bulk |
| `GetFileInformationByHandleEx` / `FileIdExtdDirectoryInfo` | Build first; supported fallback and potential sole provider | Bulk names, IDs, sizes, attributes and reparse tags; per-directory traversal |
| `FSCTL_ENUM_USN_DATA` | Not initial provider | USN enumeration lacks size fields; additional metadata lookups required |
| `FSCTL_QUERY_FILE_LAYOUT` | Preferred accelerated candidate, gated | Volume-level names, parent IDs and stream sizes; user-mode contract less clear |
| `FSCTL_GET_NTFS_FILE_RECORD` | Reject v1 | One record at a time and requires NTFS attribute parsing |
| Raw MFT reading | Reject v1 | High parser, security, consistency and maintenance cost |

### 5.1 Documented directory provider

Traverse directories using bulk `FileIdExtdDirectoryInfo` queries through read-only handles. Use documented directory access and backup semantics/privilege only as necessary. Never open file data streams to obtain metadata. Retrieve logical and allocation size, attributes, file IDs and reparse tags. Skip traversing directory reparse points under the agreed accounting policy; normalize identity, group hard links and handle access failures explicitly. Directory-entry copies of sizes may be stale, particularly for hard links; verify against authoritative file metadata for ambiguous records. Directory enumeration does not expose named streams; allocation completeness must be represented, not fabricated.

Tree walking is susceptible to moves during traversal. Track directory changes in the journal and re-enumerate affected moved/new subtrees when required to avoid missing descendants. Do not treat provider agreement alone as a correctness oracle if both share an assumption; use deterministic fixtures with known totals and a separate privileged reference walk.

### 5.2 Accelerated file layout provider

Investigate user-mode `DeviceIoControl` with `FSCTL_QUERY_FILE_LAYOUT`, `QUERY_FILE_LAYOUT_INPUT/OUTPUT`, `FILE_LAYOUT_ENTRY`, `FILE_LAYOUT_NAME_ENTRY`, `STREAM_LAYOUT_ENTRY` and relevant metadata structures. This API is documented primarily in the driver kit; user-mode use is evidenced by wimlib, not a blanket support guarantee.

- Request only required names, streams and metadata; include streams with no clusters allocated to account for resident files. Avoid extent enumeration unless needed for a proven requirement.
- Parse offsets/lengths, alignment, integer bounds, names, parent IDs and stream entries defensively. Handle restart, pagination, buffer growth and provider-specific error/status translation. No unsafe pointer reads without explicit bounds checks.
- Count only actual namespace entries, not DOS short-name aliases as additional links. Investigate file-layout name flags, reparse tags, resident streams, sparse/compressed/WOF allocation and alternate streams.
- Use read-only volume handles; verify minimum privileges, x64/ARM64 layouts, supported Windows versions and targeted file-reference filtering. Use separate handles for enumeration state if needed.
- Fall back on unsupported API/request errors; distinguish transient, permission and corruption failures. Never publish a partially enumerated index as complete. Do not silently change accounting semantics when falling back.

**Accelerator acceptance gates** (adopted from assessment, thresholds are provisional):

1. Works from intended service context with read-only access on every advertised architecture/build.
2. Matches independent known logical totals and the validated directory provider under the same accounting rules; passes churn, hard-link, reparse and failure tests.
3. Demonstrates a meaningful cold-cache advantage: proposed threshold at least 2× faster on NVMe or 5× on HDD for equivalent enumeration workloads. Report end-to-end speed as well. If the baseline meets objectives, do not ship extra complexity for a small gain. Do not weaken correctness/security to meet this gate.

   **Maintainer decision, 2026-11-29 (ADR-001, option A):**
   - **Gate 3 met by correctness, not speed.** In Phase 0B the accelerator was the more correct provider: current sizes from the file record, complete link sets, and a complete re-query by file reference. That case is accepted in place of the speed threshold. Speed was measured and is within the §12 target, but it did not meet the threshold above.
   - **Roles.** The accelerator is the primary provider for the initial build and re-query. The directory provider of §5.1 remains the fallback and the oracle.
   - **Still required.** Gates 1 and 2 must still pass on every advertised architecture and build before release.

### 5.3 Provider abstraction

Expose a small enumeration interface and normalized metadata sink. Prefer streaming, allocation-conscious records (e.g. span-based views or pooled buffers) over millions of heap objects. The sink owns batched persistence. Distinguish initial enumeration capabilities from current-state re-query capabilities; a tree walk is not itself an authoritative link-set re-query API.

Suggested conceptual contracts (not prescribed signatures):

- `IVolumeEnumerator`: capabilities, enumerate volume into sink, cancellation.
- `IFileStateReader`: read current state by full file identity; return complete link set or explicitly incomplete status, and distinguish deletion from transient failure.
- `IIndexSink`: accept normalized object plus entry data, including multiplicity, metadata completeness and provider provenance where needed.
- `IJournalReader`: capture bounds and identity, wait/read from checkpoint, report gap/reset.

Measure before introducing unsafe optimizations. An elevated console harness should validate both providers without needing a service, SQLite or Explorer DLL.

### 5.4 Initial index lifecycle

1. Discover fixed NTFS volume, validate identity and privileges, query journal ID and capture `NextUsn` as U0 before enumeration.
2. If journal absent, report explicit administrator action required; do not automatically create, resize or delete it. Indexing without a usable journal is not advertised as continuously current.
3. Build unpublished staging index. Upsert complete identities and entry sets. Track incomplete metadata and failures.
4. Read journal from U0 to captured end watermark; collect touched file identities and structural directory changes. Re-read their current state and replace the corresponding state/entry sets idempotently. Re-enumerate moved subtrees for the tree provider where needed.
5. Repeat bounded reconciliation passes (three proposed) while churn continues. Preserve a conservative replay watermark with no gap; retain unresolved work durably or avoid advancing past it. Do not assume live enumeration is an atomic snapshot.
6. Compute direct directory sums from entries, then aggregate from leaves upward once, using cycle/orphan detection and checked arithmetic. Complexity should be approximately linear for ordinary tree data. Do not propagate every file through every ancestor during bulk load.
7. Validate journal identity and retained range; if required history is lost or reset, discard staging and restart. Avoid infinite rebuild loops; surface health and retry/backoff.
8. Commit generation metadata and conservative next-to-read checkpoint, publish atomically, then begin normal monitoring. Replay of the final pass must be safe. Mark the index catching up until required pending reconciliation is complete.

A correctness requirement is convergence after activity stops and relevant open handles settle. No lost journal range, duplicate contribution or false claim of completeness is permitted. If a provider cannot meet the model under churn, it is not eligible to ship.
