# Architecture decision records

Contributors may draft or update an ADR as **proposed**. Only the maintainer marks one **accepted**.

| ADR | Title | Status |
|---|---|---|
| [ADR-001](ADR-001-initial-indexing.md) | Initial NTFS indexing mechanism | Accepted (maintainer, 2026-11-29): option A, file layout provider primary for build and re-query, directory provider as fallback and oracle; release validation on real hardware still required |
| [ADR-002](ADR-002-explorer-integration.md) | Native Explorer integration mechanism | Accepted for now (maintainer, 2026-11-29; to be revisited if needed): `_GetSize` hook, overlay load point, DLL refuses to load outside Explorer. Build recognition and anti-cheat compatibility still open |
| [ADR-003](ADR-003-service-runtime.md) | C#/.NET 10 LTS privileged Windows service; no kernel driver | Proposed (direction agreed) |
| [ADR-004](ADR-004-storage.md) | SQLite WAL, per-volume databases, materialized folder totals | Proposed (direction agreed; schema v1, publish and updates built and crash-tested in Phase 1) |
| [ADR-005](ADR-005-continuous-indexing.md) | USN journal monitoring with state-based updates | Proposed (Phase 2 built and tested in a VM; one unexplained convergence failure in 16 runs) |
| [ADR-006](ADR-006-accounting.md) | Logical size accounting rules | Proposed (most §6 rows fixture-validated; mount points, placeholders, own-data exclusion open) |
| [ADR-007](ADR-007-ipc.md) | Local named-pipe IPC | Proposed (direction agreed; protocol provisional) |
| [ADR-008](ADR-008-disclosure-policy.md) | Privileged metadata disclosure policy and service identity | Open (direction agreed by maintainer, 2026-11-28 and 2026-12-27; not accepted) |
| [ADR-009](ADR-009-anti-cheat-compatibility.md) | Anti-cheat compatibility and system integrity | Proposed (requirements agreed; compatibility unverified) |
| [ADR-010](ADR-010-deployment.md) | Deployment and signing | Proposed |
| [ADR-011](ADR-011-licence.md) | Open-source licence | Decided by maintainer, 2026-11-28 |
| [ADR-012](ADR-012-change-notifications.md) | Change notifications | Signal per drive chosen by the maintainer, 2026-12-28, and built; limits provisional |

## Template

Each ADR must include: status (proposed, accepted, rejected or superseded), context, constraints, alternatives, decision, trade-offs, evidence links and exact test environment, known limitations, compatibility, security and licensing impact, acceptance gates, and rollback or revisit conditions. Distinguish source-derived claims, assumptions and measured evidence.
