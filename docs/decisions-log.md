# Maintainer decisions log

Newest first. These override older text elsewhere; if you find a conflict, report it.

## 2026-11-28

| Topic | Decision | Still open |
|---|---|---|
| Explorer hooking (ADR-002) | An in-process hook of an undocumented Explorer function is approved in principle if no supported route works | Exact function, number of hooks, loading mechanism, refresh mechanism |
| Disclosure (ADR-008) | Simple policy for version 1: an administrator chooses at install whether all interactive local users see full folder totals. Per-user permission filtering is deferred | Default value, administrator wording, behavior when off, threat model, service account |
| Service privileges | The service runs with full administrative rights | Whether a narrower account than LocalSystem is practical |
| Licence (ADR-011) | GPL-3.0 | `GPL-3.0-only` or `GPL-3.0-or-later` |
| Test environment | Maintainer's physical Windows 11 machine; Hyper-V virtual machine for Explorer hook experiments | Virtual machine not yet created; exact OS build not yet recorded |
| Target Windows version | Windows 11 26H2 first | Exact builds, Windows 10, ARM64 hardware |
| Phase order | Phase 0A (Explorer spike) before Phase 0B (indexing harness) | — |
| Build recognition | Not decided. Options: bundled offline compatibility maps, or opt-in one-time Microsoft symbol lookup | Decide after the Phase 0A spike |
