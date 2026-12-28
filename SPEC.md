# Windows Folder Size — Project Specification

**Status:** Proposed implementation baseline; unresolved choices are explicitly gated.  
**Revision:** 0.2 · 2026-11-28 (split into core plus `docs/spec/`; maintainer decisions of 2026-11-28 applied)  
**Working name:** FolderSize (placeholder; no product name selected).  
**Licence:** GPL-3.0.  
**Audience:** Maintainers, reviewers and contributors.

## 1. Purpose and product scope

Build a lightweight, standalone, open-source Windows utility that displays indexed folder sizes in the **existing native File Explorer Size column**. The user should install it once and then browse Explorer normally. A privileged Windows service maintains folder sizes using NTFS metadata and incremental change tracking. Explorer retrieves already-calculated results rather than scanning directories.

The application must not require Everything, Windhawk, another file manager, a custom kernel driver, a separately installed database server or a persistent graphical/tray application. Operation is offline by default. An administrator-installed service is acceptable; ordinary use must not require elevation. A small per-user helper is an acceptable exception only if a reliable, narrower shell-loading mechanism cannot be established.

### Version 1 scope

- Windows 11 x64 first, starting with the maintainer's 26H2 machine (exact OS build to be recorded from `winver`). Other builds are supported only after validation; unknown builds leave Explorer unchanged. ARM64 is a compatibility goal with no test hardware confirmed. Windows 10 22H2 support is undecided.
- Fixed, local NTFS volumes only by default; support indexing multiple independent volumes and exclusions.
- Persistent initial index, precomputed logical folder totals, incremental updates, restart recovery, and explicit indexing health.
- Native Explorer Size column with numeric values, correct folder sorting, unchanged normal file behavior, and automatic refresh where validated.
- Minimal settings and diagnostics CLI; optional small settings UI. Installation, removal, and an independent Explorer integration disable mechanism.
- Security, correctness, Explorer responsiveness, and legitimate anti-cheat compatibility are release requirements, not optional polish.

### Out of scope for v1

Network shares/mapped drives, non-NTFS volumes, removable volumes by default, raw MFT parser, kernel drivers, alternate file managers, full-text/file search, content indexing, visual disk usage maps, altering folder Properties dialogs, custom display formatting, mixed folder/file sorting, and a separate size-on-disk column. Retain allocation metadata where practical, but do not promise physical disk usage accuracy in v1. No cloud service, telemetry or automatic network dependencies.

## 2. Decision register

| ID | Decision | Status |
|---|---|---|
| ADR-001 | Initial indexing via documented bulk directory enumeration first; gated `FSCTL_QUERY_FILE_LAYOUT` accelerator | **Accepted** (maintainer, 2026-11-29): option A. `FSCTL_QUERY_FILE_LAYOUT` primary for initial build and re-query; directory provider as fallback and oracle. Gate 3 reinterpreted as correctness; real-hardware validation still required |
| ADR-002 | Native Explorer integration through the narrowest viable property layer; native C++ DLL | **Accepted for now** (maintainer, 2026-11-29; to be revisited if needed): `CFSFolder::_GetSize` hook, icon overlay identifier load point, DLL refuses to load outside Explorer. Evidence: gates 1 to 4 for one module identity in a virtual machine. Build-compatibility strategy: option C direction agreed, details open. Anti-cheat compatibility unverified |
| ADR-003 | C#/.NET 10 LTS privileged Windows service; no kernel driver | Agreed direction |
| ADR-004 | SQLite WAL, per-volume databases, materialized folder totals, bounded caches | Agreed direction; Phase 1 schema v1, generation publish and atomic state-based updates built and crash-tested (process crash only) |
| ADR-005 | USN Journal monitoring and state-based incremental updates, transactional checkpoints | Agreed direction; Phase 2 built and tested in a VM (crash, gap, reset pass; 15 of 16 convergence runs exact, one unexplained) |
| ADR-006 | Logical size per directory entry, avoid traversal of directory junctions/symlinks, retain allocation metadata | Proposed; most rows fixture-validated, mount points, placeholders and own-data exclusion open |
| ADR-007 | Local authenticated asynchronous IPC using named pipes; no waiting on service from Explorer hooks | Agreed direction; protocol details provisional |
| ADR-008 | Privileged metadata disclosure policy and service identity | **Direction agreed** (maintainer, 2026-11-28): administrator opt-in at install, off by default (2026-12-27), lets all interactive local users see totals; the service always checks that the caller may list the folder; per-user filtering deferred. administrators see totals even when it is off. Threat model drafted (`docs/security/threat-model.md`); fail closed until its tests pass and the ADR is accepted |
| ADR-009 | Anti-cheat compatibility, narrow process scope, no evasion, safe disable/uninstall | Agreed requirements; compatibility is unverified |
| ADR-010 | MSI deployment (WiX candidate), signed releases, offline compatibility data | Proposed; installer/loading/signing choices pending |
| ADR-011 | Open-source licensing | **Decided** (maintainer, 2026-11-28): GPL-3.0; variant `GPL-3.0-or-later` (maintainer, 2026-11-29) |
| ADR-012 | Change notifications | **Signal per drive** (maintainer, 2026-12-28), built in the service; limits provisional, no Explorer client yet |

Each ADR has a file in `docs/adr/`. Do not treat candidate APIs, illustrative targets, or proposed implementation details as tested facts. Do not silently resolve open ADRs. Record the evidence, trade-offs, test outcomes and recommendation before promoting an ADR to accepted. Maintainer decisions are logged in `docs/decisions-log.md`.

## 3. Architecture overview

```mermaid
flowchart TD
    V[Fixed local NTFS volumes] --> P[Metadata providers]
    V --> J[USN Journal reader]
    P --> S[Staging and reconciliation]
    J --> R[State re-query and delta aggregation]
    S --> D[(Per-volume SQLite index)]
    R --> D
    D --> Q[Authorized query engine]
    Q <--> C[Bounded service cache]
    Q <--> N[Authenticated local named pipe]
    N <--> E[Native Explorer adapter + async worker + bounded cache]
    N <--> U[CLI / optional settings client]
```

The service owns indexing, storage, aggregation, authorization and health. The Explorer adapter is an unprivileged, replaceable integration boundary: it must not host SQLite, scan the filesystem recursively, implement aggregation, or load the managed runtime. NTFS is authoritative; every index is disposable and recoverable. The backend must remain usable without Explorer integration.

### Technology candidates

| Component | Baseline |
|---|---|
| Service and core | C#, .NET 10 LTS, Worker Service / Windows service hosting |
| Windows interop | Microsoft CsWin32 where supported; carefully verified native bindings otherwise |
| Database | Microsoft.Data.Sqlite, SQLite WAL, one writer per volume |
| Explorer adapter | Native C++ (provisional), minimal dependency footprint |
| Hook library if necessary | Microsoft Detours (MIT, provisional; validate target architectures and behavior) |
| IPC | Local Windows named pipes, versioned bounded protocol |
| Settings | CLI first; WPF candidate for later small settings app |
| Distribution | Self-contained .NET; Native AOT only if compatibility and benchmark results justify it |
| Installer | WiX MSI candidate, administrator installation |

No language/runtime optimization should be chosen solely on a theoretical performance advantage. Benchmark the simple implementation first.

## Section map

Sections 4 to 12 and 17 live in `docs/spec/`. Read the ones your task touches; you do not need all of them for every task.

| Section | File | Read it when working on |
|---|---|---|
| §4 Persistent storage | `docs/spec/storage.md` | Schema, SQLite, staging, checkpoints |
| §5 Initial indexing | `docs/spec/indexing.md` | Providers, harness, index lifecycle |
| §6 Logical size semantics | `docs/spec/accounting.md` | Any size calculation or fixture |
| §7 Continuous indexing | `docs/spec/continuous-indexing.md` | USN journal, re-query, deltas |
| §8 Explorer integration | `docs/spec/explorer-integration.md` | The adapter DLL, hooks, activation |
| §9 IPC and cache behavior | `docs/spec/ipc.md` | Pipe protocol, caches |
| §10 Security and anti-cheat | `docs/spec/security.md` | Anything privileged, in-process, or user-facing |
| §11 Deployment and operations | `docs/spec/deployment.md` | Installer, service lifecycle, health |
| §12 Performance and benchmarking | `docs/spec/performance.md` | Benchmarks, targets, correctness tests |
| §17 References and ADR template | `docs/spec/references.md` | Research, code reuse, writing an ADR |

## 13. Suggested repository structure

Keep the initial solution small; create modules as justified rather than scaffold every potential project before the spikes.

```text
FolderSize/
  SPEC.md
  README.md
  docs/
    spec/                      # detailed sections 4-12 and 17
    adr/
    research/
    benchmarks/
    security/
  src/
    FolderSize.Core/           # identities, metadata, accounting, contracts
    FolderSize.Indexing/       # directory provider, optional layout provider, USN/requery
    FolderSize.Storage/        # SQLite schema, staging, transactions, recovery
    FolderSize.Service/        # Windows service, authorization, lifecycle
    FolderSize.IPC/            # protocol contracts, service/client boundaries
    FolderSize.Cli/            # health, diagnostics, authorized queries
    FolderSize.Explorer/       # native C++ adapter, compatibility, bounded cache/worker
    FolderSize.Settings/       # optional later
  tests/
    unit/
    integration/
    windows-fixtures/
    benchmarks/
    explorer-spike/
  installer/
  FolderSize.sln
  LICENSE                      # GPL-3.0 (official text; do not retype)
  THIRD-PARTY-NOTICES.md
```

Prefer dependency-light projects, testable pure aggregation logic, explicit platform boundaries and strict separation of privileged and unprivileged components. Use native x64/ARM64 builds only when validated. An elevated console harness and a mock Explorer backend can be independent of the full service.

## 14. Implementation phases and handoff gates

| Phase | Work / deliverable | Exit condition |
|---|---|---|
| 0A — Explorer feasibility (critical path) | Supported alternatives, property interception, targeted hook/activation spike with mock data; numeric sort/refresh and safety tests | ADR-002 evidence and maintainer approval; otherwise stop native feature development |
| 0B — Provider research (parallel) | Elevated console harness, directory enumeration baseline, conditional file-layout provider, fixture comparisons | ADR-001 update; choose simple provider or gated accelerator based on results |
| 1 — Core model and storage | Full-ID normalization, entry/link semantics, SQLite per-volume staging, pure aggregation, checked arithmetic | Known fixture totals, transactional crash/recovery tests |
| 2 — USN reconciliation | Journal reader, authoritative re-query/link sets, delta engine, conservative checkpoints, backlog and gap recovery | Quiescent convergence equals fresh build; no lost updates or false completeness |
| 3 — Service security and IPC | Threat model, ADR-008, authenticated local pipes, policy-aware queries, status/CLI, bounded caching | Real privileged aggregates gated until authorization policy passes tests |
| 4 — Explorer integration | Approved adapter connects to service with async mock then real authorized data; compatibility and refresh | No backend waits, correct native behavior, safe disable/restart, unsupported build fallback |
| 5 — Deployment and quality | Installer, signing/provenance, service lifecycle, multi-user/architecture testing, security and legitimate compatibility review | Release criteria below; no unverified compatibility claims |
| 6 — Optional optimization | Database footprint, Native AOT, extra provider, UI, allocation mode if justified | Benchmarks demonstrate benefit; independent ADR for additional features |

Run Phase 0A first (maintainer decision, 2026-11-28); it can end or reshape the project. Parallel workstreams may investigate 0A and 0B and model fixture/accounting tests independently. Do not let workstreams independently choose conflicting architectures. Integration of branch outputs requires one maintainer-reviewed ADR, interface contracts and fixture expectations. The full backend can be useful without Explorer; do not invest in deployment/UI or raw MFT optimization before native feasibility and security decisions are sufficiently resolved.

### Initial workstreams

- Workstream A: research and prototype the narrowest native Explorer integration, only in a disposable test environment; document candidate mechanisms, exact loading/activation behavior and failures, no real privileged metadata. If Windows testing unavailable, deliver source-level findings and a reproducible test plan, not a fabricated pass.
- Workstream B: build a read-only elevated directory enumeration proof of concept and benchmark harness; validate logical size, identity and link multiplicity on deterministic fixtures. Research file layout provider before adding it. No raw MFT parser.
- Workstream C: define normalized identities, filesystem fixtures and accounting invariants; design SQLite schema and transaction/replay tests. No service privileges required for pure unit tests.
- Workstream D (research/design): produce ADR-008 threat model and disclosure options, including an explicit recommended policy and authorization/invalidation cost; do not expose real privileged data until approved.

A single lead should coordinate interfaces and ADRs. Do not launch every phase in parallel. Start with small, reviewable deliverables and actual tests. Implementers should stop at unresolved decisions rather than guess, except for reversible mock/test scaffolding.

## 15. Release acceptance criteria

- Native Size column and numeric folder sorting work in supported Explorer builds without modifying normal file operations; refresh and lifecycle tests pass.
- No hook waits on service, no unrelated process modifications, no kernel driver, no weakened OS security, no anti-cheat interference or evasion. Unknown compatibility state is reported honestly. Stable release requires documented legitimate compatibility validation and known limitation disclosure; do not claim vendor approval without evidence.
- Initial index and incremental engine match defined logical accounting under fixtures and concurrent change; durable checkpoints and crash recovery are tested. No silent journal gap, unresolved metadata presented as complete, or unauthorized aggregate disclosure.
- Database and caches remain bounded; measured performance and resource results are published, deviations from targets explained. Test large-scale volumes rather than extrapolating blindly.
- Installer/upgrade/uninstall and independent disable are tested; user files unaffected; index is recoverable; service can run independently of adapter.
- GPL-3.0 licence text and headers in place, third-party notices complete, no unauthorized code reuse, dependency versions pinned/reviewed, binaries reproducible where feasible, signing and security review documented.

## 16. Open decisions / questions before shipping

1. Interception layer and activation mechanism: accepted for now (ADR-002, 2026-11-29), to be revisited if needed. Still open: validation on the host's module identity and with Memory Integrity, the gate 3 items not run, and anti-cheat compatibility.
2. How new Windows builds become recognised (ADR-002). Direction agreed 2026-11-29: maps published by a project workflow and fetched by a low-privilege helper; to be confirmed after the Phase 0A spike. This is the one planned exception to offline-by-default operation in §1. Decided 2026-12-27: untested maps are off by default, and maps are signed through an offline root key. Signing details and the map format are open.
3. ADR-008: details decided 2026-12-27 (threat model, section 8). Open: building the controls, testing the reduced service identity, and acceptance.
4. Provider decided (ADR-001, option A, 2026-11-29). Still open: validation on physical NVMe and HDD, the host's build, ARM64 and Windows 10; a reparse tag source that sees WOF-hidden reparse points.
5. Current-state re-query and complete link-set strategy, including fallback and stale directory-entry metadata; exact journal watermark/pending-work model. `FindFirstFileNameW` is a documented candidate for link enumeration and must be tested in Phase 0B.
6. File reference normalization and data schema optimization (filename omission, link multiplicity); allocation metadata completeness and reparse/cloud semantics.
7. IPC encoding, batch limits, refresh protocol, service/cache timeouts and invalidation subscription model.
8. Target OS support matrix: exact Windows 11 builds, Windows 10 yes or no, ARM64 test hardware; installer and activation details; Native AOT feasibility; code signing and vendor compatibility testing process.
9. Product name.
