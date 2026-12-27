# ADR-008: Privileged metadata disclosure policy and service identity

**Status:** Open (direction agreed by maintainer, 2026-11-28 and 2026-12-27; not accepted)  
**Last updated:** 2026-12-27  
**Specification:** docs/spec/security.md (§10)

## Context

See the specification section above. Summarize here when this ADR is next revised.

## Decision

Direction: for version 1, an administrator chooses at install whether all interactive local users may see full folder totals. Per-user permission filtering is deferred. The service runs with full administrative rights.

Decided 2026-12-27:

- **Default: off.** The administrator has to turn the setting on.
- **Folder check.** Whatever the setting, the service answers only for a folder the caller may list. It opens the requested folder while impersonating the caller, with list access, and takes the file ID from that handle.
- **No existence oracle.** A caller who may not list a folder gets the same answer as for a folder that does not exist.

Taking the file ID from the handle also means the query path never walks names in the database. That avoids wrong matches from letter case, short names, junctions and substituted drives; `IndexStore.Resolve` folds only ASCII case and stays a diagnostic.

**What this does not protect.** With the setting on, a total still includes descendants the caller cannot list, so their combined size, and its changes over time, can be observed.

## Evidence

None yet.

## Open points and acceptance gates

Threat model; the setting's wording; behavior when off; whether a narrower service account than LocalSystem works. Until accepted, real privileged totals are not served to ordinary users.

## Alternatives, trade-offs, limitations, rollback

To be completed from the template in `docs/adr/README.md` before this ADR can be accepted.
