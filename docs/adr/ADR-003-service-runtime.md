# ADR-003: C#/.NET 10 LTS privileged Windows service; no kernel driver

**Status:** Proposed (direction agreed)  
**Last updated:** 2026-12-27  
**Specification:** SPEC.md §3

## Context

See the specification section above. Summarize here when this ADR is next revised.

## Decision

The service and core are C# on .NET 10 LTS, self-contained. Native AOT only if measurements justify it.

The service runs as LocalSystem with unneeded privileges removed and a restricted service SID (maintainer, 2026-12-27; ADR-008).

## Evidence

The published, self-contained service program was installed and run on a GitHub Actions machine (Windows Server 2025, build 26100), indexing a 256 MB virtual disk (2026-12-27; `ServiceProgramWorks` in `tests/service-unit`) [M]:

- **Identity.** LocalSystem, restricted service SID, `SeImpersonatePrivilege` declared. The token held only that and `SeChangeNotifyPrivilege`, which Windows never removes. Building, following changes, the folder check and database writes all worked, so backup privilege is not needed for them.
- **Lifecycle.** It catches up after a stop and after being killed, rebuilds after the journal is replaced, answers nothing while there is no journal, and fails to start when its pipe name is taken.
- **Log.** The event log entries contained none of the file or folder names used.
- **Memory.** 37 MB working set shortly after the first build, on a nearly empty volume. This says little about a real one.

## Provisional choices (2026-12-27)

Made to have something to test; the maintainer has not accepted them.

- **Windows service support** comes from `System.ServiceProcess.ServiceController` (maintainer agreed to the package).
- **Test volumes only.** The program refuses any volume not labelled `FSFIXTURE` until ADR-008 is accepted.
- **Settings.** Volumes and index folder are on the service's command line. The disclosure setting is `ShowTotalsToEveryone` (DWORD, exactly 1 is on) in `HKLM\SOFTWARE\FolderSize`. `foldersize show-sizes everyone` and `foldersize show-sizes administrators` change it by writing the value themselves, not through the service (2026-12-28): Windows then enforces that only administrators can, the service never needs the right to change its own disclosure setting, and it works while the service is stopped. The change is not written to the event log.
- **The index folder is created by whoever installs the service**, because the restricted service cannot create it [A].
- **Failures** are retried after 1 second, doubling up to 5 minutes. A volume that may be stale answers nothing.
- **Low disk space.** The limit is the maintainer's (1 GB or 5% of the drive that holds the index, whichever is smaller; 2026-12-28). Provisional details: measured every 10 seconds and after every batch, resumed once a tenth more than the limit is free, and retried ever more slowly when the index itself does not fit. The last steps of a build are not interrupted, so a build can go somewhat below the limit.

## Open points and acceptance gates

- Idle working set on a real-sized volume, against the 50 MB aspiration.
- Service identity: repeat on Windows 11, with `tests/service-vm/service-vm.ps1` in the test virtual machine.
- A volume whose drive letter is reassigned while the service runs is not handled.

## Alternatives, trade-offs, limitations, rollback

To be completed from the template in `docs/adr/README.md` before this ADR can be accepted.
