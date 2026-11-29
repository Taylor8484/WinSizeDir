# Development environment

Recorded 2026-11-29 from a non-elevated session on the host. Values marked _not confirmed_ could not be read without elevation or do not exist yet.

## Host

The host is the maintainer's everyday machine, used for development and for gaming. It is a **build and static-analysis machine only** for this project. See "What runs where" below.

- Machine: maintainer's physical PC, Windows 11 Pro x64
- Windows version: 26H2
- OS build: 26300.10075 (registry `CurrentBuild.UBR`; `BuildLabEx` reports `26100.1.amd64fre.ge_release.240331-1435`)
- Insider enrolment: no selection key found; _not confirmed_ from Settings
- CPU: AMD Ryzen 7 5700X, 8 cores / 16 threads
- Memory: 32 GB
- Volumes: `C:` NTFS fixed, 931 GB (170 GB free at time of recording); `D:` NTFS fixed, 1 GB, full
- Hyper-V: feature enabled, `vmms` and `vmcompute` running. The maintainer's non-elevated token cannot list virtual machines (not in Hyper-V Administrators); use an elevated terminal for Hyper-V commands
- Memory Integrity (HVCI): running
- Microsoft Defender: real-time protection on, tamper protection on
- Secure Boot: _not confirmed_ (query needs elevation: `Confirm-SecureBootUEFI`)
- Anti-cheat software installed on the host: **Riot Vanguard** (`vgk` kernel driver running, `vgc` service installed). No other probed anti-cheat service or driver was found (Easy Anti-Cheat, BattlEye, FACEIT, EA AntiCheat); a game may still install one on demand

### Explorer target modules on the host

The OS build number and the shell module versions differ. Compatibility data must be keyed by module identity, never by the OS build or marketing version.

| Module | File version | SHA-256 |
|---|---|---|
| `C:\Windows\System32\windows.storage.dll` | 10.0.26100.10068 | `0D6688DE5113481DDC78449C753C8350877581FFB438DF7154B6B8AA6964B367` |
| `C:\Windows\explorer.exe` | 10.0.26100.10068 | `B7641E46F3C8F4855957661E6B2F87E982AB869E320901E7CC6FB0EB34B80900` |
| `shell32.dll`, `ExplorerFrame.dll` | 10.0.26100.10068 | not recorded |
| `propsys.dll` | 7.0.26100.10068 | not recorded |

These values change with Windows updates. Re-record them whenever they are used as evidence.

## What runs where

| Activity | Host | Virtual machine |
|---|---|---|
| Editing, building, formatting, linting | Yes | Optional |
| Unit tests that load nothing into Explorer and need no elevation | Yes | Yes |
| Reading system binaries and public symbols (no process attach) | Yes | Yes |
| Registering a shell extension, loading any project DLL into Explorer, restarting Explorer | **Never** | Yes, after a checkpoint |
| Attaching a debugger to Explorer | **Never** | Yes |
| Elevated indexing harness against synthetic VHDX volumes | Maintainer decision pending | Yes |
| Any run alongside a protected game | **Never** | **Never** |

## Virtual machine for Explorer experiments

- Status: _not yet created_
- OS build inside the virtual machine: _not yet recorded_
- `windows.storage.dll` version and SHA-256 inside the virtual machine: _not yet recorded_. Results apply only to the module identity tested; note whether it matches the host table above
- No anti-cheat software or games are installed in the virtual machine
- A checkpoint must exist before any hook is loaded. Revert to it after each experiment session.
- Explorer hooks are never loaded on the host.

## Test volumes for indexing

- Synthetic VHDX volumes, created by the fixture script from Phase 0B.
- The host's real volumes are read only after the fixture comparison passes.

## Tools

Installed on the host:

| Tool | Version | Notes |
|---|---|---|
| Visual Studio Community 2026 | 18.12.12405.243 | Desktop C++ and .NET desktop workloads |
| MSVC toolsets | 14.52.37025, 14.44.35207 | x64, ARM64 and ARM64EC tools; ATL; Spectre-mitigated libraries; AddressSanitizer |
| MSBuild | from Visual Studio | Not on `PATH`; locate with `vswhere` |
| Windows SDK | 10.0.26100.0, 10.0.28000.0 | |
| clang-format, clang-tidy | 22.1.3 (bundled with Visual Studio) | Not on `PATH`; under `VC\Tools\Llvm\x64\bin` |
| CMake | bundled with Visual Studio | Not on `PATH` |
| .NET SDK | 11.0.100 | **No .NET 10 SDK installed.** Runtimes present: 8.0.34, 10.0.15, 11.0.0 |
| Git | 2.56.1.windows.1 | `core.autocrlf=true` |
| PowerShell | 7.6.10 | |
| winget | present | |
| WinDbg | 1.2611.4001.0 (Store package) | Includes `cdb.exe`; launch alias `WinDbgX.exe`. Never attached to Explorer on the host |
| Symbol and binary inspection | bundled with Visual Studio | `dumpbin`, `llvm-pdbutil`, DIA SDK. Enough to read a module's debug directory and public symbols from a file copy |

Not installed:

- `symchk`. Not required: a public PDB can be fetched through a WinDbg/`cdb` symbol path or directly from the Microsoft symbol server by GUID and age.
- .NET 10 SDK. Not required: projects target `net10.0` and are built with the .NET 11 SDK, pinned in `global.json` when the first C# project is created (maintainer decision, 2026-11-29).
- GitHub CLI. No Git remote is configured.

## Elevation

The indexing harness needs an elevated terminal. Explorer adapter builds do not; loading the adapter happens only inside the virtual machine.
