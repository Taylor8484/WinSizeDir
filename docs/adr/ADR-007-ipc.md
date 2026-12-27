# ADR-007: Local named-pipe IPC

**Status:** Proposed (direction agreed; protocol provisional)  
**Last updated:** 2026-12-27  
**Specification:** docs/spec/ipc.md (§9)

## Context

See the specification section above. Summarize here when this ADR is next revised.

## Decision

Local-only named pipe with explicit access control, authenticated client identity, versioned bounded batch protocol. The Explorer hook never waits on it.

## Evidence

None yet.

## Open points and acceptance gates

Wire format, batch limits, refresh and invalidation model.

The design must also cover the threats P1 to P16 in [the threat model](../security/threat-model.md), in particular:

- Creating the first pipe instance exclusively, so another local process cannot take the pipe name first and pose as the service.
- Every client, the command line included, checking that the pipe belongs to SYSTEM or Administrators before it writes anything. A false server could otherwise act as the user (threat model, P7).
- An explicit access control list, remote clients rejected, bounded messages and batches, and per-client rate limits (§9).
- The adapter's response parser. It is C++ inside Explorer, so it needs the same bounds checks and malformed-input tests as `core/module_identity.cpp`.
- Requests resolved as ADR-008 describes: the service opens the folder as the caller and looks up the file ID, never a name path in the database.

## Alternatives, trade-offs, limitations, rollback

To be completed from the template in `docs/adr/README.md` before this ADR can be accepted.
