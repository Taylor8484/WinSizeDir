# ADR-007: Local named-pipe IPC

**Status:** Proposed (direction agreed; protocol provisional)  
**Last updated:** 2026-12-27  
**Specification:** docs/spec/ipc.md (§9)

## Context

See the specification section above. Summarize here when this ADR is next revised.

## Decision

Local-only named pipe with explicit access control, authenticated client identity, versioned bounded batch protocol. The Explorer hook never waits on it.

### Provisional protocol, version 1 (2026-12-27)

Chosen to have something to test. It can change freely until the first release; the maintainer has not accepted it.

- **Form.** Little-endian binary: a 4-byte length, then version, operation and request number, then the content. The first eight bytes keep their meaning in every version. The exact layout is documented in `src/FolderSize.Ipc/Protocol.cs`.
- **Why binary.** The adapter has to read it in C++ inside Explorer, and fixed fields need the least code there.
- **Four operations so far.** The totals of up to 256 folders, given as paths; and the service's status, which is each volume's drive letter and state and whether this user gets sizes. Administrators also learn why a volume is unavailable. The third, for administrators, throws a volume's index away and builds it again. The fourth waits for a change on some drives (ADR-012). Other administrator commands are not designed.
- **First client.** `foldersize.exe` (`src/FolderSize.Cli`): `foldersize size FOLDER...`, `foldersize status` and `foldersize rebuild DRIVE`. `foldersize show-sizes` changes the disclosure setting without the pipe (ADR-003). It has no special access. Its commands, wording and exit codes are provisional too.
- **Rebuild (2026-12-28).** Accepted from callers whose Administrators group is enabled, which takes a program started as administrator. The reply means "accepted", not "done"; the status shows progress as a state only. No sizes are shown from then on, the old index is deleted before the new one is built so that it cannot come back after a restart, and a request made during a build changes nothing.
- **Limits.** 64 KiB per message; 64 connections, 8 per user and per Windows session; 5 seconds for a first request or an unread reply; 1 minute between requests; 2 seconds of opening folders per request, after which it is answered and the open is cancelled; 8 requests per user with folders still being opened; 4 waiting connections per user on top of the 8, each answered after a minute at the latest. All are guesses to be tuned.

## Evidence

`tests/service-unit` runs on an elevated Windows runner in GitHub Actions, over real pipes, with made-up totals and a temporary second user [M]. What each control has been tested for is in the [threat model](../security/threat-model.md), section 4.

## Open points and acceptance gates

Acceptance of the wire format and limits above; how the adapter uses the change signals of [ADR-012](ADR-012-change-notifications.md); administrator operations other than a rebuild, if any are needed.

The design must also cover the threats P1 to P16 in [the threat model](../security/threat-model.md), in particular:

- Creating the first pipe instance exclusively, so another local process cannot take the pipe name first and pose as the service.
- Every client, the command line included, checking that the pipe belongs to SYSTEM or Administrators before it writes anything. A false server could otherwise act as the user (threat model, P7).
- An explicit access control list, remote clients rejected, bounded messages and batches, and per-client rate limits (§9).
- The adapter's response parser. It is C++ inside Explorer, so it needs the same bounds checks and malformed-input tests as `core/module_identity.cpp`.
- Requests resolved as ADR-008 describes: the service opens the folder as the caller and looks up the file ID, never a name path in the database.

## Alternatives, trade-offs, limitations, rollback

To be completed from the template in `docs/adr/README.md` before this ADR can be accepted.
