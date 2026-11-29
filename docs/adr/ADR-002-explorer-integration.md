# ADR-002: Native Explorer integration mechanism

**Status:** Proposed. The mechanism is undecided: no mechanism, load point or build-recognition option is selected. Hooking an undocumented Explorer function was approved in principle by the maintainer on 2026-11-28.  
**Last updated:** 2026-11-29  
**Specification:** docs/spec/explorer-integration.md (§8)  
**Research notes:** docs/research/explorer-spike-notes.md

Evidence labels follow the decision-record convention:

| Label | Meaning |
|---|---|
| **[D]** | Documented by the vendor |
| **[I]** | Seen in an existing implementation at a pinned commit, read only |
| **[M]** | Measured in this project |
| **[A]** | Assumption |
| **[E]** | Estimate |
| **[P]** | Needs a proof of concept |

**No runtime behaviour of Explorer has been observed in this project.** Every statement about what Explorer does is either [D] or [I], and is **not run** here.

## Context

The product must show a folder's size as a native, numeric, sortable value in File Explorer's existing Size column, for ordinary local NTFS folders. If the size is not available, Explorer must behave normally (blank), never show a fabricated zero (SPEC §1 and §8). The Explorer side is an unprivileged native DLL. It must never wait on IPC, disk or the service on Explorer's property path (§8, ADR-007).

Maintainer decisions that apply, quoted from `docs/decisions-log.md`:

- 2026-11-28: "An in-process hook of an undocumented Explorer function is approved in principle if no supported route works." Still open: "Exact function, number of hooks, loading mechanism, refresh mechanism".
- 2026-11-28, build recognition: "Not decided. Options: bundled offline compatibility maps, or opt-in one-time Microsoft symbol lookup". To be decided "after the Phase 0A spike".
- 2026-11-29: "Nothing is tested against, registered with or loaded into Explorer on the host."
- Phase 0A standing decision: external injection is not approved.

## Constraints

- **Order of approaches.** Use a supported route if one is demonstrated, then narrow property interception, then a targeted internal hook (§8).
- **Hook path.** No IPC, disk access, recursive scan, long-held lock or service wait. On a cache miss, show the normal value and queue background work (§8).
- **Process scope.** Only the genuine interactive Explorer process. No unrelated process is modified, there are no global hooks and no external injection (§8, §10, Phase 0A standing decisions).
- **Unknown builds.** An unknown module identity leaves Explorer unchanged. Compatibility is keyed to the exact module identity, not to the OS build or marketing version (§8, `docs/dev-environment.md`).
- **Normal behaviour.** Copy, move and delete semantics, disk-space checks, property dialogs and file dialogs must be unchanged (§8).
- **Licence.** `GPL-3.0-or-later`. Reused code must be verified and recorded (ADR-011, SPEC §17).

## Alternatives considered

| # | Alternative | Evidence so far | Status |
|---|---|---|---|
| 1 | `IColumnProvider` column handler | Support "has been removed as of Windows Vista" [D] ([IColumnProvider](https://learn.microsoft.com/en-us/windows/win32/api/shlobj/nn-shlobj-icolumnprovider)) | Documented as not applicable |
| 2a | Property handler registered by file extension (`PropertySystem\PropertyHandlers\.<ext>`) | Handlers "are always associated with specific file types" [D] ([Initializing Property Handlers](https://learn.microsoft.com/en-us/windows/win32/properties/building-property-handlers-property-handlers)). Registration is keyed by extension [D] ([Registering and Distributing Property Handlers](https://learn.microsoft.com/en-us/windows/win32/properties/prophand-reg-dist)) | Documented as not applicable to folders |
| 2b | Property handler on the `Directory` object type (`Directory\ShellEx\PropertyHandler`) | Listed handler subkey "Metadata, IPropertyStore, PropertyHandler", but `Directory` is not documented as accepting it [D] ([handlers](https://learn.microsoft.com/en-us/windows/win32/shell/handlers)). `System.Size` is `IsInnate = true`, "provided by the file system" [D] ([System.Size](https://learn.microsoft.com/en-us/windows/win32/properties/props-system-size), [typeInfo](https://learn.microsoft.com/en-us/windows/win32/properties/propdesc-schema-typeinfo)). DirSize registers here, and also hooks, which suggests the handler alone was not enough for it [I] | **Plausible; needs a VM test** [P] |
| 3 | `IShellFolder2`, `IColumnManager`, `.propdesc` schema, cloud provider properties | Respectively: a namespace-extension interface; column-set management only; property descriptions only; custom properties for sync-root items only [D] (links in the research notes) | Documented as not applicable |
| 4 | Narrow property-store interception, at an implementation of `IPropertyStore::GetValue` | `CFSFolderPropertyStore::GetValue` exists in the target module at RVA `0xB4790` [M]. DirSize detours a property store's `GetValue` found through a vtable slot [I]. Whether that store is the one that serves `System.Size` to the Details view is unknown [A] | Candidate; needs a VM test [P] |
| 5 | Targeted internal hook: `CFSFolder::_GetSize` in `windows.storage.dll` | Present at RVA `0x76C60` in the target module [M]. Used by three references [I]. Those references also intercept `CRecursiveFolderOperation::Prepare/Do`, so that copy operations keep their original behaviour, and `CDefCollection::Item_GetValue/_GetItemProperty`, so that the view extracts the value instead of using cached find data [I] | Candidate; only if 2b and 4 fail [P] |
| 6 | Directory-enumeration hook (`NtQueryDirectoryFile`) | Rewrites directory metadata for every caller in the process. The reference itself recorded that other programs saw changed sizes [I] | Avoid by default (§8); needs a separate ADR |
| 7 | UI overlay, replacement file manager, namespace extension, kernel driver | Rejected or prohibited by §8 | Rejected |

### Load points (how code reaches Explorer)

Observations only; **none is selected**.

| Load point | Evidence | Status |
|---|---|---|
| Context-menu handler | Documented trigger: "before a file's shortcut menu is displayed" [D]. Used by Folder Size Lite to turn hooking on after a user action [I] | Acceptable for the research prototype only (§8). Not install-and-forget |
| Icon overlay identifier | Initialised by the Shell; not reloaded by `SHCNE_ASSOCCHANGED` [D]. DirSize uses one "to force DLL load at Explorer startup" [I] | Candidate for automatic activation; needs a VM test of when and where it loads [P] |
| Property handler on `Directory` | As alternative 2b | Candidate; needs a VM test [P] |
| Windhawk engine | Third-party engine | Out of scope (SPEC §1) |
| External injection | Used by Everything Folder Size Column (`CreateRemoteThread(LoadLibraryW)`) [I] | **Not approved; not a candidate** |

## Decision / recommendation

No decision. This proposal records the alternatives and the evidence so far. **Recommendation:** run the VM tests in the order §8 requires (2b, then 4, then 5), and choose only after gates 1 to 4 have produced evidence. The recommendation for a mechanism and an activation path remains to be written after Session 2.

### Build recognition (open sub-decision; neither option chosen)

Both options give the adapter the same thing: a map from an exact module identity (file version, SHA-256, PE timestamp and SizeOfImage) to function RVAs. They differ in where the map comes from.

| | Option A: bundled offline maps | Option B: opt-in one-time symbol lookup per new build |
|---|---|---|
| How | The project ships the map for each tested module identity. A new Windows build needs a project release | On a new build, after the user opts in, fetch the public PDB, or a map derived from it, and resolve the names locally |
| Evidence | The project already derives every RVA offline from the public PDB [M]. Folder Size Lite prepares a per-identity map once from a published cache and then runs offline [I] | The Microsoft symbol server served the PDB by GUID and age without credentials [M]. Everything Folder Size Column resolves the symbol at runtime inside Explorer through DbgHelp [I]. The Windhawk mod resolves symbols at runtime through its engine [I] |
| Network | None at runtime | Relaxes the no-runtime-network rule (§8); needs maintainer approval |
| Validation | Each identity can be tested before release | The names resolve, but behaviour on an untested build is not validated. A matching symbol name is not proof of a compatible signature or behaviour (§8) [A] |
| Delay after a Windows update | Until a project release | Until the user opts in and the lookup succeeds |

**Spike-only safety catch, not a design choice.** The spike's compiled-in allow-list is empty, and it does not contain the development host's identity. It does not select option A.

## Trade-offs

- A supported route, if 2b works, avoids undocumented interfaces. But the documentation describes `System.Size` as innate and filesystem-provided [D], so a handler's value may be ignored [A].
- Interception at a property store (4) or at `_GetSize` (5) depends on undocumented signatures that can change with any Windows update [A]. Option 5 needs more cooperating hooks in the references (copy-engine guard and value extraction) [I]. That increases the surface that must be validated per build.
- Automatic loading without a user action has, in the references, been done only through an icon overlay identifier [I]. Its process scope and its load timing are unmeasured [P].

## Evidence and exact environment

- **Host (static study only):** Windows 11 Pro x64, OS build 26300.10075 (26H2). AMD Ryzen 7 5700X, 32 GB. Memory Integrity running; Defender real-time and tamper protection on; Secure Boot not confirmed. Riot Vanguard installed. Details in `docs/dev-environment.md`.
- **Module studied** (a file copy, never a running process): `windows.storage.dll` 10.0.26100.10068.
  - SHA-256 `0D6688DE5113481DDC78449C753C8350877581FFB438DF7154B6B8AA6964B367`.
  - PE timestamp `0x7C6BAD9E`, SizeOfImage `0x8C4000`.
  - PDB GUID `{F96FC940-EF03-B2F3-1219-3D696A054FC6}`. Age 1 in the image record and the PDB DBI stream; age 2 in the PDB info stream (difference not explained by documentation) [M].
- **Symbols and RVAs:** see `docs/research/explorer-spike-notes.md`, "Symbols found" [M]. These match the Windhawk project's published map for the same PDB identity [M]. Public symbols give names, not verified signatures [A].
- **Version check:** `GetFileVersionInfoW` reported 6.2 instead of 10.0 for system DLLs to an executable without a `supportedOS` manifest. Reading the `RT_VERSION` resource directly reported 10.0 [M]. Any identity check must not use the manifest-dependent API.
- **Reference projects and commits:** see the research notes, "Provenance" [I]. No code was copied.
- **Host unit tests** of the non-Explorer pieces (cache, queue, worker, mock backend, identity checks): 34 of 34 pass in Debug and Release [M]. These are not Explorer evidence.
- **Builds tested in Explorer:** none. Gates 1 to 4: **not run**.

## Known limitations

- Nothing has run in Explorer. Every runtime statement in this record is [D] or [I].
- Only one module identity has been studied.
- ARM64 has not been looked at.
- No virtual machine exists yet, so its module identity is unknown. Results will apply only to the identity tested there.

## Compatibility, security and licensing impact

- **Compatibility.** Every candidate other than 2b uses undocumented functions and needs per-identity validation. Unknown identities must leave Explorer unchanged (§8).
- **Security and anti-cheat.** Any in-process interception changes Explorer's memory. This is unverified for anti-cheat compatibility (ADR-009). Process scope must be proven (gate 3). External injection is excluded.
- **Licensing.** Microsoft Detours v4.0.1 (MIT) is pinned and fetched for the spike but currently unused (`THIRD-PARTY-NOTICES.md`). No reference code is reused.

## Open points and acceptance gates

1. **Gate 1 [P]:** 2b, then 4, then 5. Each tried route recorded as pass, fail or not run with evidence.
2. **Gate 2 [P]:** numeric folder sort; files unchanged; blank versus zero; refresh after a late value (`SHCNE_UPDATEITEM`, [D] for the API, behaviour [P]); no feedback loop.
3. **Gate 3 [P]:** automatic activation through a registered-extension route; only the interactive Explorer holds the module; Explorer restart, logoff, disable, removal.
4. **Gate 4 [P]:** delayed, hung and disconnected mock backend; thousands of requests; timing evidence that hook calls never wait.
5. **Build recognition:** option A or B (maintainer decision, after the spike).
6. **Licence of the reference mod (maintainer).** The Windhawk mod's notice says "GNU General Public License v3.0" with no "or later", and its repository has no licence file at commit `3c8f043569ef635470b94b8c7be3ea34b767d6f1` [I]. Two other references state that they adapt code from it [I].
   - Whether code derived from these could be combined with this `GPL-3.0-or-later` project, and under what terms, is not resolved.
   - Until it is, nothing is copied from them.
7. **Explorer adapter.** Writing the adapter DLL was stopped in Session 1 and is with the maintainer to decide how it proceeds.

## Rollback or revisit conditions

- If no registered-extension route loads the adapter, stop and report; external injection is not approved.
- If a route needs a security feature weakened, or Explorer crashes twice on the same approach, stop.
- If the build-recognition choice starts to be made implicitly by code, stop.
- If no approach passes gates 1 to 4, halt the native path and ask the maintainer to decide scope (§8 gate 7).
- Revisit whenever the target module identity changes.
