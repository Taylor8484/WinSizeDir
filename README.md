# WinSizeDir

Shows folder sizes in the Size column of the normal Windows File Explorer.

**This is a work in progress.** There's no installer or release yet, and so far everything has only been tested in a virtual machine against test volumes. Don't expect it to work on your machine yet.

## Why

Explorer leaves the Size column blank for folders. The usual workarounds are a separate disk-usage tool or a replacement file manager. I wanted the sizes in Explorer itself, sortable like any other column, without anything else to open.

Calculating a folder's size on demand is slow, so WinSizeDir doesn't. A background service indexes the drive once, then follows the NTFS change journal to keep the totals current. When Explorer asks for a folder's size, the answer is already there.

## Design

```mermaid
flowchart LR
    V[Local NTFS volumes] --> I[Indexer]
    J[USN change journal] --> I
    I --> D[(SQLite index<br/>per volume)]
    D --> S[Windows service]
    S <-->|named pipe| A[Explorer adapter]
    A --> E[Explorer Size column]
```

There are two separate parts:

- **The service** (C#, .NET 10) runs with the privileges needed to read file system metadata. It builds the index, keeps it updated from the USN journal and stores folder totals in one SQLite database per volume.
- **The Explorer adapter** (C++) is a small DLL loaded into Explorer. It asks the service for sizes in the background and caches the answers. It never scans the disk itself or makes Explorer wait. If the service has no answer, the folder looks the same as it does without WinSizeDir.

Some rules I'm sticking to:

- Only read-only, documented Windows APIs: no kernel driver and no raw MFT parsing.
- The index can be thrown away and rebuilt at any time. If something is missing or the journal has a gap, the total is marked incomplete rather than guessed.
- Sizes are logical file sizes. Hard links, alternate data streams, junctions and other reparse points are handled by the rules in [ADR-006](docs/adr/ADR-006-accounting.md), and each rule has a test fixture.
- The adapter only loads into `explorer.exe`, and it switches itself off on Windows builds it hasn't been tested against.
- It shouldn't get in the way of anti-cheat or security software, and it must be easy to turn off and uninstall.

The detailed design is in [SPEC.md](SPEC.md). The reasoning behind each major choice is in the [decision records](docs/adr/).

## Progress

- [x] **Explorer spike:** proved the adapter approach works, using mock data in a VM ([ADR-002](docs/adr/ADR-002-explorer-integration.md))
- [x] **Initial indexing:** directory and file-layout providers built and checked against each other ([ADR-001](docs/adr/ADR-001-initial-indexing.md))
- [x] **Storage:** per-volume SQLite index, crash-tested
- [ ] **Journal updates:** in progress, with USN reconciliation, gap handling and long soak tests
- [ ] **Service, security and IPC:** in progress. The service and a command-line tool run with the permission checks, on test volumes only. Real sizes won't be shown to users until the disclosure policy ([ADR-008](docs/adr/ADR-008-disclosure-policy.md)) is settled
- [ ] **Explorer integration with real data, installer, first release**

Open questions are listed in [SPEC.md §16](SPEC.md).

## Building

You need Windows 11 x64, the .NET 11 SDK and, for the native code, Visual Studio 2026 with the C++ workload.

```powershell
dotnet build FolderSize.slnx -c Debug
dotnet run --project tests/indexing-unit -c Debug --no-build
dotnet run --project tests/storage-unit -c Debug --no-build
dotnet run --project tests/service-unit -c Debug --no-build

# native Explorer spike: format check, build, test, lint
pwsh -NoProfile -File tests\explorer-spike\spike.ps1 all
```

GitHub Actions builds the C# code and runs both unit-test projects on Windows for every push. Run the storage tests from an elevated prompt to include the index directory permission tests; otherwise they are reported as not checked. The native code is only checked by hand.

The project files still use `FolderSize`, the name the code had before the repository was created.

Don't load the Explorer adapter or run the elevated indexing harness on a machine you care about. Use a throwaway Hyper-V VM and the synthetic VHDX volumes; [docs/dev-environment.md](docs/dev-environment.md) explains the setup.

## Layout

```text
src/FolderSize.Indexing/   NTFS metadata providers and USN journal reader
src/FolderSize.Storage/    SQLite index, totals, journal sync
tests/                     unit tests, indexing harness, Explorer spike
docs/spec/                 detailed specification
docs/adr/                  decision records
docs/research/             research notes
```

## Licence

[GPL-3.0-or-later](LICENSE). Third-party code is listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
