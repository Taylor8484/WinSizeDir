# ADR-007: Local named-pipe IPC

**Status:** Proposed (direction agreed; protocol provisional)  
**Last updated:** 2026-11-28  
**Specification:** docs/spec/ipc.md (§9)

## Context

See the specification section above. Summarize here when this ADR is next revised.

## Decision

Local-only named pipe with explicit access control, authenticated client identity, versioned bounded batch protocol. The Explorer hook never waits on it.

## Evidence

None yet.

## Open points and acceptance gates

Wire format, batch limits, refresh and invalidation model.

## Alternatives, trade-offs, limitations, rollback

To be completed from the template in `docs/adr/README.md` before this ADR can be accepted.
