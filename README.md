# WinSizeDir

**Folder sizes in the native Windows File Explorer Size column, from an index kept up to date with NTFS metadata.**

> **Work in progress — pre-alpha.** There is no installer and no release. Nothing here is ready for everyday use. The parts that exist are tested only in a virtual machine and on synthetic test volumes. No claim is made about compatibility with any Windows build, anti-cheat software or other system software.

Explorer leaves the Size column empty for folders. WinSizeDir aims to fill it with each folder's total size, using Explorer's own column, sorting and look. You install it once and keep browsing as usual, with no separate file manager, tray app or third-party search tool.

`FolderSize` is the internal working name used in the code and documents. No product name has been chosen yet.

## How it is meant to work

```mermaid
flowchart LR
    V[Local NTFS volumes] --> I[Indexer<br/>read-only metadata]
    J[USN change journal] --> I
    I --> D[(Per-volume<br/>SQLite index)]
    D --> S[Privileged service<br/>authorization and status]
    S <-->|local named pipe, async| A[Explorer adapter<br/>native C++, unprivileged]
    A --> E[Explorer Size column]
```

The work is split into two parts that never share a process:

- **A privileged Windows service (C#, .NET 10)** builds an index from NTFS metadata, keeps it current from the USN change journal, and stores precomputed folder totals in one SQLite database per volume. It decides what each user may see.
- **An unprivileged Explorer adapter (native C++)** shows totals that the service has already calculated. It never scans the disk, never waits on the service inside Explorer's property path, and never shows a made-up zero. When it has no answer, Explorer behaves as it normally does.

### Design principles

- **Read-only, documented APIs.** No kernel driver, no raw MFT parsing, no writes to the file system, no global hooks.
- **The index is disposable.** NTFS is the source of truth. The index can be rebuilt at any time, recovers from crashes through atomic checkpoints, and marks totals as incomplete instead of guessing when data is missing or the journal has a gap.
- **Correct accounting first.** Logical size per directory entry. Hard links, alternate data streams, reparse points and junctions follow written rules in [ADR-006](docs/adr/ADR-006-accounting.md), and every rule is checked against test fixtures.
- **A narrow footprint in Explorer.** The adapter loads only into `explorer.exe` and turns itself off on any Windows build it does not recognise.
- **Plays fair with system software.** No interference with or evasion of anti-cheat or security tools, and a safe way to disable and uninstall.
- **Measure before optimizing.** The simple implementation is built and benchmarked first.

## Status

| Phase | Area | State |
|---|---|---|
| 0A | Explorer integration feasibility | Spike done in a VM with mock data; [ADR-002](docs/adr/ADR-002-explorer-integration.md) accepted for now. One Windows module build tested |
| 0B | Initial indexing providers | Directory and file layout providers built; [ADR-001](docs/adr/ADR-001-initial-indexing.md) accepted. Real-hardware validation pending |
| 1 | Index storage | Per-volume SQLite index with atomic publish, crash-tested |
| 2 | Journal-driven updates | In progress: USN reconciliation, gap and reset handling, convergence soak tests |
| 3 | Service security and IPC | Not started. No real privileged sizes are shown to users until the disclosure policy ([ADR-008](docs/adr/ADR-008-disclosure-policy.md)) is accepted |
| 4–5 | Explorer integration, installer, release | Not started |

Open questions, such as how new Windows builds are recognised and Windows 10 and ARM64 support, are listed in [SPEC.md §16](SPEC.md).

## Repository layout

```text
SPEC.md                    Project specification: scope, decision register, phases
docs/spec/                 Detailed specification sections
docs/adr/                  Architecture decision records
docs/decisions-log.md      Maintainer decisions (these override older text)
docs/research/             Research notes and findings
docs/benchmarks/           Raw benchmark output
src/FolderSize.Indexing/   NTFS metadata providers, USN journal reader
src/FolderSize.Storage/    SQLite index, totals, journal sync
tests/indexing-unit/       Unit tests for parsers and aggregation
tests/storage-unit/        Storage, crash and pending-work tests
tests/indexing-harness/    Elevated harness for synthetic VHDX volumes (VM only)
tests/explorer-spike/      Native Explorer spike: core library, tests, adapter (VM only)
```

## Building

Requirements: Windows 11 x64, the .NET 11 SDK (pinned in `global.json`, targeting `net10.0`), and Visual Studio 2026 with the C++ workload for the native spike.

```powershell
# .NET projects and unit tests (non-elevated)
dotnet build FolderSize.slnx -c Debug
dotnet run --project tests/indexing-unit -c Debug --no-build
dotnet run --project tests/storage-unit -c Debug --no-build

# Native Explorer spike: build, test, format check and lint (non-elevated)
pwsh -NoProfile -File tests\explorer-spike\spike.ps1 all
```

> **Do not load the Explorer adapter or run the elevated indexing harness on your everyday machine.** They are experiments, meant for a disposable Hyper-V virtual machine and synthetic VHDX test volumes. See [docs/dev-environment.md](docs/dev-environment.md) and [tests/explorer-spike/README.md](tests/explorer-spike/README.md).

## Contributing

The project is at an early stage and its direction is set through the decision records. Before proposing a change, read `SPEC.md` and the relevant ADR. Decisions marked as open are still to be made by the maintainer.

## Licence

[GPL-3.0-or-later](LICENSE). Third-party components and their licences are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
