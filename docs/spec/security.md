# SPEC section 10: Security and anti-cheat (ADR-008/009)

Part of the FolderSize specification. `SPEC.md` holds scope, the decision register and the map of all sections. Section numbers are kept so cross-references such as "see §10" still work.

## 10. Security and anti-cheat (ADR-008/009)

### Privileged service and disclosure (direction agreed; ADR-008 not yet accepted)

> **Maintainer decision, 2026-11-28:** version 1 uses a simple policy. An administrator explicitly chooses at install time whether all interactive local users may see full folder totals. Per-user permission filtering is deferred. This is a fourth option beside the three listed below. ADR-008 must still document the threat model, the setting's default, the wording shown to the administrator, and behavior when the setting is off. The interim development rule below stays in force until ADR-008 is accepted.
>
> **Maintainer decision, 2026-12-27:** the setting defaults to off, and the service always checks that the caller may list the requested folder. While it is off, administrators still see totals. The service runs as LocalSystem with a reduced identity. The wording, threats and release tests are in `docs/security/threat-model.md` (ADR-008).

A service installed by an administrator may use elevated privileges to obtain volume metadata, including objects that a normal user cannot access. This is not permission to disclose that metadata. Checking the requested folder's ACL alone is insufficient: its total can reveal restricted descendants. A full privileged aggregate is not automatically the same as the aggregate a caller could calculate.

Before exposing real sizes to ordinary Explorer clients, produce ADR-008 choosing a documented disclosure policy:

1. Suppress totals unless the complete contributing subtree is authorized under the caller's token, or maintain a conservative verified policy that can establish equivalent protection.
2. Return permission-filtered totals computed/cached for a specific authorization context; define partial totals explicitly and evaluate latency/cost.
3. Restrict privileged totals to explicitly authorized administrators/diagnostic use, honoring actual effective tokens and policy; this may compromise ordinary Explorer UX and needs maintainer approval.

**Interim development rule:** use mock data or isolated synthetic fixtures for normal-user Explorer integration. Fail closed for real privileged aggregate requests until a safe policy is accepted. Do not treat admin installation as consent for every user to see every subtree. Security must not be traded away to meet the 5 ms lookup target. Permission changes, group/token changes, inherited ACLs, reparse points and cache revocation need a tested design. Avoid timing/error/existence leaks where practical.

Evaluate a dedicated service identity, service SID, required privileges, and restricted ACLs before accepting LocalSystem. Enable only required privileges (e.g. backup/volume access if necessary); verify actual minimum privileges on Windows. Use read-only volume handles with appropriate sharing, metadata-only access, a narrow allowed set of FSCTLs, no volume lock/dismount, no raw writes. Explicit administrator consent is required before any journal creation or resizing; such management is outside automatic v1 behavior. Protect binaries, installation directory, database, settings and logs from standard-user writes. No user-controllable privileged DLL/plugin loading. Validate all native structures and IPC lengths; use checked arithmetic and bounded allocations.

### Anti-cheat and system integrity requirements

The indexing service's documented read-only APIs are expected to be lower risk than in-process Explorer modifications, but **neither component is proven compatible**. Code signing and Explorer-only scope reduce some risk but are not approval or a guarantee. The objective is legitimate, transparent interoperability; do not attempt to bypass, conceal, disable, detect for evasion, or interfere with anti-cheat, EDR, antivirus or OS integrity controls.

- No game process/file modification, memory access, debugging or hooks; no unrelated process memory access, arbitrary injection, kernel drivers, global keyboard/mouse hooks or system-wide API hooks.
- No changes to Secure Boot, Memory Integrity/HVCI, Windows Defender, protected processes, security exclusions, anti-cheat configuration or enforcement. Never advise users to disable security to run the product.
- Prefer ordinary documented COM activation over any external process modification; neither COM activation nor Detours guarantees compatibility. Any proposed exception needs explicit ADR review before implementation.
- Explorer integration is independently disableable, with a clear restart requirement if necessary to unload code. Provide clean full disable/uninstall; the user can retain the index with the adapter disabled. Do not automatically toggle behavior around running games or anti-cheat; document incompatibilities and direct users to vendor guidance.
- Sign release service, DLL, CLI/UI, helper (if approved) and installer via Authenticode when feasible. Provide public source, build instructions, dependency/license manifest and hashes. Signing is not whitelisting. Treat release signing/provenance and vendor outreach as deployment work, not a claimed certification.
- Compatibility validation: first service-only, then full integration; Windows Defender, Secure Boot and Memory Integrity enabled; representative Riot Vanguard (League of Legends/VALORANT), Easy Anti-Cheat, BattlEye, Valve Anti-Cheat and FACEIT environments. Follow vendors' rules; seek feedback where available. Do not run experimental hooks alongside protected games or use valuable live accounts as test subjects; obtain appropriate test environment and vendor guidance before protected-game testing. Record exact versions, dates and outcome (pass/fail/not tested); do not claim universal anti-cheat compatibility. If blocked or flagged, stop and investigate through legitimate support channels, not evasion.

### Required threat-model tests

Test ordinary user vs admin, multiple users and denied descendants, inherited ACL changes, privilege changes, spoofed client identity, malformed/oversized pipe messages, unauthorized admin commands, remote pipe access, unauthorized invalidation subscriptions, stale cached authorized responses, database/config tampering, reparse races, malformed provider buffers, disk exhaustion and log redaction. Treat the service as a privileged security boundary. Failing authorization tests block release.
