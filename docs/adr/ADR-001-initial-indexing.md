# ADR-001: Initial NTFS indexing mechanism

**Status:** Proposed (direction agreed; accelerator pending proof of concept)  
**Last updated:** 2026-11-28  
**Specification:** docs/spec/indexing.md (§5)

## Context

See the specification section above. Summarize here when this ADR is next revised.

## Decision

Build the documented directory provider (`FileIdExtdDirectoryInfo`) first, as fallback and possible sole provider. Evaluate `FSCTL_QUERY_FILE_LAYOUT` as a gated accelerator. Reject USN enumeration, per-record retrieval and raw MFT reading for version 1. Reconcile by re-reading current state; never derive sizes from journal records.

## Evidence

No measurements of our own yet. Evidence so far is in `docs/research/Initial NTFS Indexing Architecture Assessment.md`, which labels each claim as documented, implemented elsewhere, assumed, estimated or untested.

## Open points and acceptance gates

Phase 0B: fixture comparison, benchmarks, the three accelerator gates in §5.2, link enumeration strategy.

## Alternatives, trade-offs, limitations, rollback

To be completed from the template in `docs/adr/README.md` before this ADR can be accepted.
