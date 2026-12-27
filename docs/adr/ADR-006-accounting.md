# ADR-006: Logical size accounting rules

**Status:** Proposed  
**Last updated:** 2026-12-27  
**Specification:** docs/spec/accounting.md (§6)

## Context

See the specification section above. Summarize here when this ADR is next revised.

## Decision

Logical length of the unnamed data stream, counted once per directory entry. No traversal of junctions, symbolic links or mount points. Allocated size kept separately with completeness flags.

## Evidence

Fixture validation, as of 2026-11-29 (Phase 0B fixture `R:\fx`, both providers, and the Phase 1 stored index). Details are in `docs/research/indexing-harness-notes.md` and `docs/research/storage-notes.md`.

| §6 row | Evidence |
|---|---|
| Normal files | Fixture totals exact, both providers and the stored index [M] |
| Hard links, once per entry, several in one parent | Fixture: three names in two directories plus one under a denied directory. Mutation test: a second name in the same directory, writing through one name, removing a name [M] |
| DOS aliases not counted | 8.3 names enabled on the fixture volume; not counted by either provider [M] |
| Directories contribute nothing themselves | Fixture totals [M] |
| Junctions, symbolic links not traversed, contribute nothing | Fixture junction, directory link and file link [M]. **Volume mount points not tested** |
| Other reparse points and cloud placeholders | **Not tested** with real placeholders. WOF-hidden reparse points on a system volume are counted by logical size but classified with tag 0 [M] |
| Alternate data streams excluded | Fixture 7,000-byte named stream not counted [M] |
| Sparse and compressed files: logical length | Fixture [M] |
| Totals above 64 bits are unknown | Model tests with sizes near the limit (ADR-004, schema v3) [M]. **Not tested** with real sparse files |
| Resident files: real logical length | Fixture [M] |
| NTFS metadata excluded | The layout provider skips records 0 to 15 except the root, and their children. The directory provider never sees them [M] |
| Inaccessible objects | Counted with backup privilege. Reported as a failed, incomplete directory without it [M]. Disclosure is ADR-008 |
| Own application data excluded | **Not built**: there is no service location yet |
| Unknown is not zero | Stored as NULL, with counts of unknowns per total. Model tests include unknown sizes [M] |

## Open points and acceptance gates

- Every row in the §6 table must be validated on a fixture. The rows still open are volume mount points, cloud placeholders, other reparse tags (including the WOF tag classification), and the exclusion of the service's own data.
- This record stays **proposed**; the evidence above supports the rules as written.

## Alternatives, trade-offs, limitations, rollback

To be completed from the template in `docs/adr/README.md` before this ADR can be accepted.
