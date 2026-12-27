# ADR-003: C#/.NET 10 LTS privileged Windows service; no kernel driver

**Status:** Proposed (direction agreed)  
**Last updated:** 2026-12-27  
**Specification:** SPEC.md §3

## Context

See the specification section above. Summarize here when this ADR is next revised.

## Decision

The service and core are C# on .NET 10 LTS, self-contained. Native AOT only if measurements justify it.

## Evidence

None yet.

## Open points and acceptance gates

- Idle working set measurement against the 50 MB aspiration.
- Service identity (with ADR-008). The code needs only backup privilege and read-only volume handles.
  - Test whether a per-service account is enough. Microsoft documents that opening a volume needs administrative privileges ([CreateFileW, "Physical Disks and Volumes"](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-createfilew)), so it may not be.
  - If LocalSystem is needed, declare the service's required privileges so the others are removed from its token, and give it a restricted service SID. Keep the impersonation privilege: the check in ADR-008 needs it.
  - `ProtectedDirectory` admits only SYSTEM and Administrators; another identity would have to be added there.

## Alternatives, trade-offs, limitations, rollback

To be completed from the template in `docs/adr/README.md` before this ADR can be accepted.
