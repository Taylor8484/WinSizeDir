# ADR-008: Privileged metadata disclosure policy and service identity

**Status:** Open (direction agreed by maintainer, 2026-11-28 and 2026-12-27; not accepted)  
**Last updated:** 2026-12-27  
**Specification:** docs/spec/security.md (§10)

## Context

The service can read every name and size on a volume. A folder total can reveal files the person asking may not list. The threat model is in [docs/security/threat-model.md](../security/threat-model.md).

## Decision

Direction: for version 1, an administrator chooses at install whether all interactive local users may see full folder totals. Per-user permission filtering is deferred.

Decided 2026-12-27:

- **Default: off.** The administrator has to turn the setting on.
- **Folder check.** Whatever the setting, the service answers only for a folder the caller may list. It opens the requested folder while impersonating the caller, with list access, and takes the file ID from that handle.
- **No existence oracle.** A caller who may not list a folder gets the same answer as for a folder that does not exist.
- **While the setting is off, administrators still see totals**, elevated or not. Other users see blanks.
- **While it is on**, everyone signed in to a desktop sees them, including through Remote Desktop. File sharing, services and background tasks do not count.
- **Installer wording** is fixed in the threat model, section 8. The command that turns the setting on shows the same explanation and asks for a "yes", unless a script names `--yes`. It says plainly that sizes include files the person cannot open.
- **Service identity:** LocalSystem with unneeded privileges removed and a restricted service SID.

Taking the file ID from the handle also means the query path never walks names in the database. That avoids wrong matches from letter case, short names, junctions and substituted drives; `IndexStore.Resolve` folds only ASCII case and stays a diagnostic.

**What this does not protect.** With the setting on, a total still includes descendants the caller cannot list, so their combined size, and its changes over time, can be observed.

## Evidence

The setting's effect, the folder check and the single answer for "no" are built and pass on made-up totals with two real ordinary users and an administrator, also when all three ask at the same moment, and with the installed service on a test volume with one ordinary user and an administrator, running with the reduced identity [M] (`tests/service-unit`). The full list of tests is in the threat model, section 9; it is not complete. Missing: a connection from another computer; a run on Windows 11; and the tests for parts not built yet (change notifications, compatibility maps, the Explorer adapter).

## Open points and acceptance gates

The tests in the threat model, section 9, pass, including a run with the reduced identity. Until accepted, real privileged totals are not served to ordinary users.

## Alternatives, trade-offs, limitations, rollback

- **Per-user filtered totals.** The real fix for what the setting reveals. Deferred for its cost.
- **Off means nobody, or elevated programs only.** Rejected: Explorer normally runs without elevation, so sizes would be blank for administrators too.
- **A dedicated account in Administrators.** Rejected: it has administrator rights anyway [A].
- **Two processes.** Deferred: better isolation, but a second protocol to secure.
- **Limitations.** The risks that remain are in the threat model, section 7.
- **Rollback.** Turning the setting off takes effect on the next request. Sizes already on screen cannot be taken back.
