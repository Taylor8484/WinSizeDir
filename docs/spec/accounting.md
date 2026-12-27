# SPEC section 6: Logical size semantics (ADR-006)

Part of the FolderSize specification. `SPEC.md` holds scope, the decision register and the map of all sections. Section numbers are kept so cross-references such as "see §10" still work.

## 6. Logical size semantics (ADR-006)

The Size column represents logical file length, not physical disk usage. Define these rules consistently for initial scans and incremental updates:

| Case | Proposed rule |
|---|---|
| Normal files | Unnamed `$DATA` stream logical length in bytes |
| Hard links | Count once per real directory entry, including multiple entries in same parent; not unique physical file size |
| DOS aliases | Do not count a short-name alias as another hard link |
| Directories | Own allocation excluded; total is sum of contributing descendant entries |
| Directory junctions, symlinks, volume mount points | Do not traverse; no target contribution |
| Other reparse points / cloud placeholders | Classify explicitly; never hydrate file contents; ordinary file placeholder logical length may count; unknown directory reparse tags do not trigger traversal; validate behavior before claiming coverage |
| Alternate data streams | Excluded from v1 logical size; allocation metadata may include them if available and defined |
| Sparse / compressed files | Logical length, not compressed physical allocation |
| Totals above the largest signed 64-bit size | Unknown for that directory and its ancestors, never wrapped or capped; possible through sparse files and hard links |
| Resident files | Real logical length; allocation semantics validated separately |
| NTFS internal metadata | Exclude filesystem metadata from ordinary folder tree using validated rules |
| Inaccessible objects | May exist in privileged index, but never disclose unauthorized aggregates; see ADR-008 |
| Own application data | Explicitly excluded to prevent self-index churn; document this exception |

Keep allocated size separately with source/completeness flags; do not sum per-link allocations and call the result unique physical disk usage. Hard links (especially Windows/WinSxS) can make logical folder totals exceed physical usage. A future allocated/unique mode needs its own semantics and proof. Do not use unknown size as zero; zero is valid only for a known empty object/folder.
