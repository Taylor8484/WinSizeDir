# SPEC section 17: Research references and source provenance

Part of the FolderSize specification. `SPEC.md` holds scope, the decision register and the map of all sections. Section numbers are kept so cross-references such as "see §10" still work.

## 17. Research references and source provenance

The design consolidates the project discussion and the supplied **Initial NTFS Indexing Architecture Assessment (2026-11-28)**. That report separates documented facts, existing implementations, assumptions, estimates and proof-of-concept needs. Its benchmarks were not independently reproduced for this specification. Preserve that evidence discipline in all ADRs. The following links are research starting points from the discussion/assessment, not endorsements or verified current license/version claims.

### Windows APIs / indexing

- Microsoft: [FSCTL_QUERY_FILE_LAYOUT](https://learn.microsoft.com/en-us/windows-hardware/drivers/ifs/fsctl-query-file-layout), [QUERY_FILE_LAYOUT_INPUT](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntifs/ns-ntifs-_query_file_layout_input), [FILE_ID_EXTD_DIR_INFO](https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-file_id_extd_dir_info).
- Microsoft: [FSCTL_ENUM_USN_DATA](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-fsctl_enum_usn_data), [FSCTL_READ_USN_JOURNAL](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-fsctl_read_usn_journal), [FSCTL_GET_NTFS_FILE_RECORD](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-fsctl_get_ntfs_file_record).
- [wimlib](https://wimlib.net/) and its Windows capture implementation: file-layout enumeration precedent; inspect exact version and licence before reuse.
- [camembert Windows link-count dossier](https://github.com/Haibread/camembert/blob/main/docs/design/windows-nlink-dossier.md): published measurements cited by the assessment; reproduce independently.
- [Microsoft CsWin32](https://github.com/microsoft/CsWin32); [SQLite WAL](https://sqlite.org/wal.html).

### Explorer integration and comparison projects

- [Windhawk Better file sizes in Explorer details](https://windhawk.net/mods/explorer-details-better-file-sizes): reference for internal hooks, sorting and caching. GPL-licensed; compatible with this project's GPL-3.0 licence, subject to the checks below.
- [Folder Size Lite](https://github.com/cedgeremek/folder-size-lite): lightweight Explorer integration reference, reportedly GPL-3.0.
- [DirSize for Explorer](https://github.com/ducky0518/dir-size-for-explorer): alternative hook/property interception and service/history reference, reportedly MIT.
- [Everything Folder Size Column](https://github.com/NathanOtano/everything-folder-size-column): lifecycle/asynchronous integration reference, reportedly GPL-3.0 with proprietary backend dependency.
- [SwiftList](https://github.com/SwiftList/SwiftList): C# NTFS indexing/service reference, reportedly MIT.
- [Folder Size for Windows](https://sourceforge.net/projects/foldersize/): historical shell integration/service precedent.
- [Microsoft Detours](https://github.com/microsoft/Detours): provisional MIT hooking library; verify release architecture support.

Before copying any source, confirm repository, exact commit, file-level licence, dependencies and notices. The project is licensed GPL-3.0 (maintainer decision, 2026-11-28), so GPL-3.0-compatible source may be reused, including translated or adapted code, provided its licence is verified at the exact commit and its copyright notices are kept. Code under GPL-2.0-only or any licence incompatible with GPL-3.0 must not be copied. MIT-licensed components such as Detours are compatible. Record provenance for borrowed code and retain required notices.

### ADR template

Each ADR must include status (proposed/accepted/rejected/superseded), context, constraints, alternatives, decision, trade-offs, evidence links and exact test environment, known limitations, compatibility/security/licensing impact, acceptance gates, and rollback or revisit conditions. Distinguish source-derived claims, assumptions and measured evidence. A contributor cannot mark an open product/security choice accepted without maintainer review.
