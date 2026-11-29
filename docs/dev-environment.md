# Development environment

Fill in the blanks before the first working session. If a blank is still empty, record it where you can and note what could not be confirmed.

## Host

- Machine: maintainer's physical PC, Windows 11 x64
- Windows version: 26H2
- OS build (from `winver`): _not yet recorded_
- Windows edition (Hyper-V needs Pro, Enterprise or Education): _not yet recorded_
- Anti-cheat software installed on the host: _not yet recorded_

## Virtual machine for Explorer experiments

- Status: _not yet created_
- OS build inside the virtual machine: _not yet recorded_
- A checkpoint must exist before any hook is loaded. Revert to it after each experiment session.
- Explorer hooks are never loaded on the host.

## Test volumes for indexing

- Synthetic VHDX volumes, created by the fixture script from Phase 0B.
- The host's real volumes are read only after the fixture comparison passes.

## Tools to install

Versions are recorded here once installed; none are confirmed yet.

- .NET 10 SDK
- Visual Studio Build Tools with the C++ desktop workload (x64; ARM64 only if tested)
- Windows SDK
- Git
- Hyper-V

## Elevation

The indexing harness needs an elevated terminal. Explorer adapter builds do not; loading the adapter happens only inside the virtual machine.
