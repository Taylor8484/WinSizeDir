# Maintainer decisions log

Newest first. These override older text elsewhere; if you find a conflict, report it.

## 2026-11-29

| Topic | Decision | Still open |
|---|---|---|
| Licence variant (ADR-011) | `GPL-3.0-or-later`. Source files carry `SPDX-License-Identifier: GPL-3.0-or-later` | — |
| Host role | The host is the maintainer's everyday machine and is used to write, build and statically analyse code only. Nothing is tested against, registered with or loaded into Explorer on the host | Where the elevated indexing harness runs (Phase 0B) |
| Virtual machine | Explorer experiments, and the development sessions that run them, take place inside the Hyper-V virtual machine | Virtual machine not yet created |
| Explorer adapter spike | The adapter DLL and its interception code are written and iterated inside the virtual machine, against a checkpoint, not on the host. The host work stops at the Explorer-independent core library and its tests | Whether any reference-project code is adapted (licence point in ADR-002) |
| Repository | The project will be published as a public repository | Remote not yet created |
| .NET toolchain (ADR-003) | Projects target `net10.0`. They are built with the installed .NET 11 SDK, pinned in `global.json` when the first C# project is created. No .NET 10 SDK is installed | — |

## 2026-11-28

| Topic | Decision | Still open |
|---|---|---|
| Explorer hooking (ADR-002) | An in-process hook of an undocumented Explorer function is approved in principle if no supported route works | Exact function, number of hooks, loading mechanism, refresh mechanism |
| Disclosure (ADR-008) | Simple policy for version 1: an administrator chooses at install whether all interactive local users see full folder totals. Per-user permission filtering is deferred | Default value, administrator wording, behavior when off, threat model, service account |
| Service privileges | The service runs with full administrative rights | Whether a narrower account than LocalSystem is practical |
| Licence (ADR-011) | GPL-3.0 | Variant decided 2026-11-29: `GPL-3.0-or-later` |
| Test environment | Maintainer's physical Windows 11 machine; Hyper-V virtual machine for Explorer hook experiments | Virtual machine not yet created; exact OS build not yet recorded |
| Target Windows version | Windows 11 26H2 first | Exact builds, Windows 10, ARM64 hardware |
| Phase order | Phase 0A (Explorer spike) before Phase 0B (indexing harness) | — |
| Build recognition | Not decided. Options: bundled offline compatibility maps, or opt-in one-time Microsoft symbol lookup | Decide after the Phase 0A spike |
