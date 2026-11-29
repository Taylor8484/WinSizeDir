# ADR-005: USN journal monitoring with state-based updates

**Status:** Proposed (direction agreed; reconciliation untested)  
**Last updated:** 2026-11-28  
**Specification:** docs/spec/continuous-indexing.md (§7)

## Context

See the specification section above. Summarize here when this ADR is next revised.

## Decision

The journal identifies which objects changed; current state is always re-read. Object, entry, totals and checkpoint commit in one transaction.

## Evidence

None yet.

## Open points and acceptance gates

Link-set re-query strategy, watermark and pending-work model, churn convergence tests.

## Alternatives, trade-offs, limitations, rollback

To be completed from the template in `docs/adr/README.md` before this ADR can be accepted.
