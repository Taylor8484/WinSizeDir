# ADR-003: C#/.NET 10 LTS privileged Windows service; no kernel driver

**Status:** Proposed (direction agreed)  
**Last updated:** 2026-11-28  
**Specification:** SPEC.md §3

## Context

See the specification section above. Summarize here when this ADR is next revised.

## Decision

The service and core are C# on .NET 10 LTS, self-contained. Native AOT only if measurements justify it.

## Evidence

None yet.

## Open points and acceptance gates

Idle working set measurement against the 50 MB aspiration.

## Alternatives, trade-offs, limitations, rollback

To be completed from the template in `docs/adr/README.md` before this ADR can be accepted.
