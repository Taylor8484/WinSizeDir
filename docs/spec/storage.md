# SPEC section 4: Persistent storage (ADR-004)

Part of the FolderSize specification. `SPEC.md` holds scope, the decision register and the map of all sections. Section numbers are kept so cross-references such as "see §10" still work.

## 4. Persistent storage (ADR-004)

Use a catalog and independent index per volume, stored under an ACL-protected service-owned directory (illustrative path):

```text
%ProgramData%\FolderSize\
  config.json
  catalog.db
  Indexes\
    <volume-key>.db
    <volume-key>.staging.db
  Logs\
```

Do not key databases by drive letter; letters can change. Associate a persistent volume identity (volume GUID plus validated serial/identity metadata) with journal identity and schema version. Handle cloned/reformatted/reconnected volumes conservatively. All object IDs are scoped to a volume. Encode full NTFS file references including sequence bits losslessly; choose an explicit SQLite representation for unsigned 64-bit values and normalize the directory API's wider file IDs only after proving equivalence. Never truncate IDs blindly.

### Logical schema (not final SQL)

| Entity | Required data |
|---|---|
| Volume metadata / checkpoint | Volume identity, schema/accounting version, journal ID, next-to-read USN, generation, index status, last successful update |
| Filesystem objects | Full file reference, object type, relevant attributes, logical size in bytes, allocation size or unknown, optional reparse tag / last observed USN, metadata validity flags |
| Directory entries | File reference, parent directory reference, name or equivalent link identity/multiplicity; directory names retained |
| Folder totals | Directory ID, precomputed logical bytes, optional allocated bytes with completeness indicator, file/folder counts if justified, update generation and status |

Start with an explicit, correctness-first entry representation for all names. A later schema optimization may omit ordinary filenames and store parent multiplicities / sparse hard-link tables if complete link-set reconciliation and path resolution still work. Multiple hard links within the same parent count separately. Benchmark size, performance and correctness before adopting this optimization. No full paths, file contents, thumbnails, timestamps or extensions unless required by a documented correctness or security need.

Use integer byte counts and checked arithmetic. Index keys for parent traversal, file-ID entry lookup and folder-total reads. Handle invalid/missing hierarchy records explicitly; do not silently assign them to root. Keep schema/accounting versioned and rebuild safely when incompatible.

### Database operation

- Use one writer per volume, prepared statements, batched transactions, WAL and bounded connection/cache use; keep reader transactions short.
- Update file state, links, all affected folder totals and the durable journal checkpoint atomically in the same volume transaction. Publish/invalidate in-memory cache only after commit. Verify durability under crash/power interruption rather than assuming every SQLite configuration has identical guarantees.
- Initial indexing uses a disposable staging generation. Publish only after reconciliation and validation, via a tested atomic generation switch. Coordinate active readers and WAL/SHM files; never rename a live SQLite database independently of its sidecars. Keep an existing published generation available only if safe and explicitly marked stale.
- Monitor WAL size, free space, database health, schema version and checkpoint validity. Database corruption or loss triggers a rebuild, never repair/write operations on user filesystem data.
- Do not create a self-generated journal feedback loop. Exclude service-owned index, staging, WAL, logs and other internal writable artifacts consistently from accounting and monitoring work. Document that those bytes are omitted from displayed totals. Keep journal cursor advancing through ignored records. Use bounded logs and no filenames by default.
- Explorer never opens the database directly. Restrict directory and file access to service identity and authorized administrators: open the index with `IndexDirectory.OpenProtected` (ADR-004).
