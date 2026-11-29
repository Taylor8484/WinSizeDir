# ADR-006: Logical size accounting rules

**Status:** Proposed  
**Last updated:** 2026-11-28  
**Specification:** docs/spec/accounting.md (§6)

## Context

See the specification section above. Summarize here when this ADR is next revised.

## Decision

Logical length of the unnamed data stream, counted once per directory entry. No traversal of junctions, symbolic links or mount points. Allocated size kept separately with completeness flags.

## Evidence

None yet.

## Open points and acceptance gates

Fixture validation of every row in the §6 table.

## Alternatives, trade-offs, limitations, rollback

To be completed from the template in `docs/adr/README.md` before this ADR can be accepted.
