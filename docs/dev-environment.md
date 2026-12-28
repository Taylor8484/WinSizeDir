# Development environment

Recorded 2026-11-29 from a non-elevated session on the host. Values marked _not confirmed_ could not be read without elevation or do not exist yet.

## Host

The host is the maintainer's everyday machine, used for development and for gaming. It is a **build and static-analysis machine only** for this project. See "What runs where" below.

- Machine: maintainer's physical PC, Windows 11 Pro x64
- Windows version: 26H2
- OS build: 26300.10075 (registry `CurrentBuild.UBR`; `BuildLabEx` reports `26100.1.amd64fre.ge_release.240331-1435`)
- Insider enrolment: none found. The build comes from public packages installed by hand on 2026-11-28:
  - KB5121794, the enablement package for the retail 26H2 release
  - KB5132057, the optional preview cumulative update of 2026-11-19 (OS builds 26300.10075 and 26200.10075), with KB5043080 as its checkpoint prerequisite
  - This is a public but optional preview build. Machines that take only the monthly security updates are on a different `windows.storage.dll` until that content reaches them
  - 24H2, 25H2 and 26H2 share one servicing base, which is consistent with the shell modules carrying 26100 version numbers on a 26300 build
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
| Elevated indexing harness against synthetic VHDX volumes | No (maintainer, 2026-11-29); a later host benchmark needs separate approval | Yes |
| Installing the service with `tests\service-vm\service-vm.ps1` | No, the script refuses | Yes |
| Any run alongside a protected game | **Never** | **Never** |

## Virtual machine for Explorer experiments

- Status: created 2026-11-29; recorded the same day from a non-elevated session inside the guest. Preparation is incomplete, see "Not yet in place" below
- Hyper-V Generation 2 guest (`Win32_ComputerSystem.Model` is `Virtual Machine`), 8 virtual processors, 100 GB disk, Windows 11 Pro x64 26H2
- Memory: about 3.6 GB visible to the guest at the time of recording, 0.9 GB free; the plan calls for 8 GB or more
- OS build inside the virtual machine: 26300.9457 (registry `CurrentBuild.UBR`). Installed updates listed by `Get-HotFix`: KB5121794, KB5124007, KB5126052, KB5129195, KB5135000. No restart pending
- The guest's module identity **does not match the host**. The maintainer decided on 2026-11-29 to start with this identity; results apply to it only

| Module | File version (`FileVersionRaw`) | SHA-256 |
|---|---|---|
| `C:\Windows\System32\windows.storage.dll` | 10.0.26100.9444 | `CF4793B9E7570F1C6621515D634E2FEE115B51F6009A19E0D1A5D24CEFB55703` |
| `C:\Windows\explorer.exe` | 10.0.26100.9444 | `87811A107EED62900B230C49A252170D6A7307E94A08307CE972F9B9B8155D54` |
| `shell32.dll` | 10.0.26100.9278 | `57231C16611C536A5905395858AF37120BCE730092786238B1A9DFAB0DB7AFAC` |
| `ExplorerFrame.dll` | 10.0.26100.9278 | `D19F66B2E85E1C444ADF3F663D5B342408DB0D2AFA4EA614CDCCB3359F15778A` |
| `propsys.dll` | 7.0.26100.9278 | `78911871779F2231F59E5705CF4AD1746C25EA2B7A0B0D64EC91723A209A465D` |

- Read versions with `VersionInfo.FileVersionRaw`. The `FileVersion` string of `windows.storage.dll` in this guest reads 10.0.26100.9278 while `FileVersionRaw` reads 10.0.26100.9444
- Modules in one installation carry different revisions, so compatibility data is keyed per module
- Security state: Defender real-time protection and tamper protection on. Virtualization-based security and Memory Integrity are **not running** in the guest (they are on the host). Secure Boot and the virtual TPM are _not confirmed_ (queries need elevation)
- Put in place later on 2026-11-29: the build toolchain and PowerShell 7 (the spike builds, tests and lints in the guest); Windows Update paused until 2027-01-01; the `LocalDumps\explorer.exe` crash-dump key (full dumps to `C:\CrashDumps\explorer`, at most 5); a Git remote
- .NET SDK 11.0.100 and .NET runtime 10.0.15 installed machine-wide with `winget` on 2026-11-29 for Phase 0B, matching the host (decision D3). `dotnet` is under `C:\Program Files\dotnet`
- Phase 0B fixture volumes: `C:\FolderSizeFixtures\fixture.vhdx` (1 GiB dynamic, `R:`, label `FSFIXTURE`) and `C:\FolderSizeFixtures\bench.vhdx` (24 GiB dynamic, `S:`, label `FSBENCH`, 1,000,000 files). Both attached at the end of the session; remove with `tests\indexing-harness\fixture.ps1 remove`
- Still not in place: standard user accounts (the only account is an administrator); a checkpoint (the maintainer waived it for the Phase 0A runs)
- User Account Control is set to "never notify" (`ConsentPromptBehaviorAdmin=0`, `EnableLUA=1`), a change from the security defaults. The maintainer keeps it that way because the virtual machine is used only for this project (decision, 2026-11-29). Elevated commands therefore run without a prompt; results that depend on UAC prompting are not representative
- No anti-cheat software or games are installed in the virtual machine (checked: installed programs, the Vanguard services and driver, modules loaded in Explorer)
- A checkpoint must exist before any hook is loaded. Revert to it after each experiment session.
- Explorer hooks are never loaded on the host.

## Test volumes for indexing

- Synthetic VHDX volumes, created by the fixture script from Phase 0B.
- The host's real volumes are read only after the fixture comparison passes.

## Trying the service in the virtual machine

In an elevated PowerShell 7, from the repository. The script needs the fixture drive `R:` and only reads it.

```powershell
pwsh -File tests\indexing-harness\fixture.ps1 attach           # if R: is not there; "create" and "populate" if it never was
pwsh -File tests\indexing-harness\fixture.ps1 journal-create   # if the drive has no change journal
pwsh -File tests\service-vm\service-vm.ps1 install
pwsh -File tests\service-vm\service-vm.ps1 check               # compares every fixture folder with its known total
& 'C:\Program Files\FolderSize-VM\foldersize.exe' status
& 'C:\Program Files\FolderSize-VM\foldersize.exe' rebuild R:     # optional: a new index, from an elevated terminal
& 'C:\Program Files\FolderSize-VM\foldersize.exe' show-sizes everyone   # optional: ordinary users see sizes too; "administrators" turns it off
pwsh -File tests\service-vm\service-vm.ps1 remove
```

The service does not start with Windows. GitHub Actions runs the same script on Windows Server 2025.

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
