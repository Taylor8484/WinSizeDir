# ADR-004: SQLite WAL, per-volume databases, materialized folder totals

**Status:** Proposed (direction agreed)  
**Last updated:** 2026-11-28  
**Specification:** docs/spec/storage.md (§4)

## Context

See the specification section above. Summarize here when this ADR is next revised.

## Decision

One SQLite database per volume keyed by persistent volume identity, WAL mode, one writer per volume, staging generation with atomic publish.

## Evidence

None yet.

## Open points and acceptance gates

Schema, 64-bit ID representation, publish mechanism, crash tests; whether file names can be omitted.

## Alternatives, trade-offs, limitations, rollback

To be completed from the template in `docs/adr/README.md` before this ADR can be accepted.
