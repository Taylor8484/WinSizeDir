# SPEC section 8: Explorer integration (ADR-002 — mechanism OPEN, highest project risk)

Part of the FolderSize specification. `SPEC.md` holds scope, the decision register and the map of all sections. Section numbers are kept so cross-references such as "see §10" still work.

## 8. Explorer integration (ADR-002 — mechanism OPEN, highest project risk)

> **Maintainer decision, 2026-11-28:** an in-process hook of an undocumented Explorer function is approved in principle if no supported route works. The exact symbol, hook count, loading mechanism and refresh mechanism remain open and need ADR-002 evidence. The preferred order below still applies.

The non-negotiable product objective is the existing native Size column for ordinary filesystem directories, not an overlay or alternate file manager. There is no identified documented extension point that supplies this property for ordinary Explorer folders. Admin installation does not solve that limitation. `IColumnProvider` is obsolete for modern Explorer; ordinary property handlers, `IPropertyStore`, `IShellFolder2` and `IColumnManager` are not established as a supported override mechanism. Verify supported alternatives first; do not assume that registering a property handler solves the requirement.

### Candidate approaches

| Approach | Evaluation |
|---|---|
| Supported Shell property/column extension | Lowest risk; investigate whether a supported route exists; no demonstrated native folder Size override |
| Targeted property-store interception | Test whether `IPropertyStore::GetValue` or a narrower relevant implementation can supply `PKEY_Size` to the actual filesystem view, including numeric sorting and refresh; documented interface does not mean interception is supported |
| Targeted internal Explorer property hook | `CFSFolder::_GetSize` in `windows.storage.dll` is a candidate evidenced by Windhawk-derived projects. Undocumented signature/behavior and additional caching/sorting hooks may be required. Use only if narrower alternatives fail |
| Low-level directory enumeration hooks | DirSize provides a reference; broad metadata modification could alter file operations. Avoid as default; no approval to ship without a separate ADR and safety evidence |
| UI overlay | Does not supply native numeric property or reliable sorting; rejected |
| Custom shell namespace / replacement manager | Does not meet ordinary native Explorer requirement; rejected for v1 |
| Kernel/filesystem filter driver | Unnecessary scope and compatibility risk; prohibited |

**Preferred order:** supported solution if demonstrated; narrowly scoped property interception; targeted internal Explorer hook if necessary. Microsoft Detours (MIT) is the provisional hooking library for x64/ARM64; do not write a custom hook engine. The exact symbol, function signature, number of hooks, loading mechanism and refresh mechanism remain undecided. No broad API hooking as a shortcut. Do not build a general-purpose injector or framework.

### DLL activation / lifecycle candidates

- Prefer legitimate registered COM shell extension activation if an appropriate documented extension mechanism can reliably load the adapter in the normal Explorer session. Do not assume a context-menu extension activates automatically or is Explorer-exclusive. A manual context-menu action is acceptable for the research prototype only, not the final install-and-forget experience.
- If a suitable COM activation path cannot be established, evaluate a minimal unprivileged per-user logon helper/watcher only under a separate reviewed ADR. Do not implement external DLL injection by default; any alternative must be explicitly assessed against safety and anti-cheat requirements. The privileged service never injects into user sessions or processes.
- Ensure hooks are active only in the genuine interactive File Explorer process, not other applications hosting Shell interfaces or common file dialogs. No changes to unrelated process memory, global hook registration, privileged injection, or modification of Windows system files.
- Avoid heavy work, IPC, COM calls or blocking operations in `DllMain` / loader lock. Design and test attach/detach, module lifetime, in-flight hook calls, Explorer restart, multiple windows/processes and session logoff. If safe live unloading cannot be guaranteed, require an explicit Explorer restart to disable/uninstall; do not force terminate processes silently.

### Hook and display behavior

- On ordinary files or unsupported shell objects, preserve original behavior. Restrict augmentation to validated local indexed NTFS filesystem directories; no virtual folders, network paths or arbitrary shell namespace items.
- Return a numeric unsigned 64-bit size property in the appropriate verified property representation, not a formatted string. Preserve native Explorer formatting and sorting where possible. Do not fabricate file sizes or alter underlying filesystem metadata.
- Hook execution must be bounded and must never wait for IPC, disk, database, filesystem traversal, a long-held lock, or the service. On cache miss return the original blank/default behavior and enqueue deduplicated background work. Keep cache lookups cheap and allocation-light; return unknown if capacity is exceeded or identity cannot safely be resolved. Use bounded worker queues with cancellation.
- On authorized response, update the local cache and request a coalesced property refresh via a supported mechanism such as `SHChangeNotify`, if proven sufficient. Confirm that native sorting refreshes correctly and does not create a feedback loop. Avoid globally refreshing Explorer or continuously resorting views.
- Invalidate on identity change, permission change, generation change, service disconnect/restart, TTL expiry, disable or user/session changes. Until security policy is established, do not serve stale privileged cached values when authorization cannot be established.
- Do not alter copy/move/delete semantics, disk-space checks, property dialogs, file picker behavior or shell extension interoperability. Mixed file/folder sorting and formatting changes are optional later, not permission to add extra hooks now.

### Windows compatibility and fail-safe operation

If internal hooks are necessary, use validated compatibility metadata keyed by exact target module identity/build and architecture, not just a Windows marketing version or fixed address. Validate target identity and expected ABI/behavior before activation. Bundled offline compatibility maps are the provisional default. Microsoft symbol server lookup may be a development/build-time tool; no runtime network dependency. Do not use speculative binary pattern matches or dynamically resolved symbols as sole evidence of compatibility. Unknown or untested builds must leave Explorer unchanged. Provide a documented opt-in compatibility update process if needed.

**Open sub-decision (ADR-002):** how new Windows builds become recognised. Option A: bundled offline compatibility maps only, which needs a project release after Windows updates that change the target module. Option B: an opt-in, one-time symbol lookup from Microsoft's symbol server per new build, which relaxes the no-runtime-network rule. Do not implement option B without maintainer approval.

> **Maintainer decision, 2026-11-29 (direction; confirm after the Phase 0A spike):** a third option is preferred. Compatibility maps are generated by an automated workflow in the project's GitHub repository and fetched from there, not from Microsoft's symbol server. A low-privilege helper does the download and parsing; the privileged service does not parse downloaded content. This relaxes the no-runtime-network rule for this one purpose. Details and open points are in ADR-002. Do not implement it before it is confirmed.
>
> **Maintainer decision, 2026-12-27:** untested maps do not activate unless the user opts in, and maps are signed through an offline root key (ADR-002).

If service unavailable, index unavailable, permission denied, adapter incompatible or cache invalid: native Explorer continues normally with blank folder sizes. Error handling must be local, bounded and non-disruptive. Include a user-visible status in diagnostics, not intrusive dialogs from Explorer.

### Integration proof-of-concept gates (before full product development)

1. Demonstrate a native numeric folder Size value with a hardcoded/mock source in a disposable Windows test VM, using the smallest viable intervention. Test the supported property route and property-store candidate before committing to internal hooks.
2. Demonstrate folder numerical sorting, normal file behavior and refresh after a previously missing value becomes available. Verify blank/unknown vs zero.
3. Establish safe, repeatable automatic activation or report the limitation. Verify only intended Explorer processes are modified. Test Explorer restart, logoff, disable and uninstall.
4. Introduce an asynchronous mock backend: delayed/hung service, timeout, disconnect, stale data, hundreds/thousands of requests, and rapid navigation. Prove that Explorer remains responsive and hook calls never wait for backend work.
5. Test file operations and dialogs, third-party shell extensions where practical, different Explorer windows and multiple users. Compare against unmodified Explorer. No crashes or semantic regressions accepted.
6. Test exact Windows builds and architectures advertised; reject unknown builds safely. Validate Windows security features remain enabled. Evaluate antivirus and anti-cheat compatibility before approving the loading approach (see §10).
7. Produce ADR-002 with evidence, selected hook(s)/activation path, support matrix, limitations, licensing provenance and rollback strategy. If no approach passes, halt the native integration path and ask the maintainer to decide whether to change scope. Do not silently substitute an overlay or file manager.
