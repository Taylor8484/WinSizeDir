# ADR-008: Privileged metadata disclosure policy and service identity

**Status:** Open (direction agreed by maintainer, 2026-11-28; not accepted)  
**Last updated:** 2026-11-28  
**Specification:** docs/spec/security.md (§10)

## Context

See the specification section above. Summarize here when this ADR is next revised.

## Decision

Direction: for version 1, an administrator chooses at install whether all interactive local users may see full folder totals. Per-user permission filtering is deferred. The service runs with full administrative rights.

## Evidence

None yet.

## Open points and acceptance gates

Threat model; the setting's default and wording; behavior when off; whether a narrower service account than LocalSystem works. Until accepted, real privileged totals are not served to ordinary users.

## Alternatives, trade-offs, limitations, rollback

To be completed from the template in `docs/adr/README.md` before this ADR can be accepted.
