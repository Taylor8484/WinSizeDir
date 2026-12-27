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

None yet.

## Open points and acceptance gates

- Idle working set measurement against the 50 MB aspiration.
- Service identity: test the reduced LocalSystem identity on Windows.
  - Declare the required privileges, so Windows removes the others from the token. Keep impersonation: the check in ADR-008 needs it.
  - Backup privilege is probably not needed. The layout query worked as LocalSystem without it (ADR-001) [M]; only reparse-tag lookups and the fallback directory provider use it. Test before declaring it.
  - `ProtectedDirectory` admits only SYSTEM and Administrators. A restricted service SID needs its own write access, or the service cannot write its index [A]. Both the class and the pipe can now admit that one SID (2026-12-27); not yet tried with a real restricted service.

## Alternatives, trade-offs, limitations, rollback

To be completed from the template in `docs/adr/README.md` before this ADR can be accepted.
