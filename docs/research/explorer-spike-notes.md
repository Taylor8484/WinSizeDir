# Phase 0A Explorer spike: notes

Status: steps 1 to 3 of the Phase 0A brief (supported routes, reference study, static study of the target module), done on the development host on 2026-11-29. Gates 1 to 4 are **not run**: they need the Hyper-V virtual machine, which does not exist yet.

Nothing in this file was observed inside a running Explorer. No process was attached to or opened, nothing was registered, and nothing was loaded into Explorer.

## Evidence labels

| Label | Meaning |
|---|---|
| **[D]** | Documented by Microsoft; the page is linked |
| **[S]** | Read from source code or a published file at the commit given; not executed |
| **[M]** | Measured on the development host by running a command or test given here |
| **[A]** | Assumption |
| **[NR]** | Not run; needs a test in the virtual machine |

Reading source code is never runtime evidence. A [S] statement says what code is written to do, not what it does on any Windows build.

## Host environment for the static study

- Windows 11 Pro x64, OS build 26300.10075, as in `docs/dev-environment.md`. [M]
- Target module: `windows.storage.dll`, read only from a copy in a scratch folder. [M]
- Tools: Visual Studio 2026 18.12 `dumpbin`, `undname`, `llvm-pdbutil` 22.1.3, and `curl`. [M]
- Memory Integrity, Defender real-time protection and tamper protection were left on. Nothing was changed. [M]

## Step 3: static study of the target module

### Module identity

| Field | Value | How obtained |
|---|---|---|
| File | `C:\Windows\System32\windows.storage.dll`, copied to a scratch folder | [M] |
| File version | 10.0.26100.10068 | [M] `VersionInfo.FileVersionRaw` on the copy |
| SHA-256 | `0D6688DE5113481DDC78449C753C8350877581FFB438DF7154B6B8AA6964B367` | [M] identical for the copy and the original; matches `docs/dev-environment.md` |
| File size | 9,339,760 bytes | [M] |
| Machine | x64 (`0x8664`) | [M] `dumpbin /headers` |
| PE TimeDateStamp | `0x7C6BAD9E` (decimal 2087431582) | [M] `dumpbin /headers` |
| SizeOfImage | `0x8C4000` (decimal 9191424) | [M] `dumpbin /headers` |
| DLL characteristics | High-entropy VA, dynamic base, NX compatible, Control Flow Guard | [M] `dumpbin /headers` |
| `.text` section | virtual address `0x1000`, virtual size `0x69981C` | [M] `dumpbin /headers` and `llvm-pdbutil dump -section-headers` agree |
| CodeView record | `RSDS`, GUID `{F96FC940-EF03-B2F3-1219-3D696A054FC6}`, age **1**, file name `Windows.Storage.pdb` | [M] `dumpbin /headers`, debug directory |
| Public PDB, PDB info stream | GUID `{F96FC940-EF03-B2F3-1219-3D696A054FC6}`, age **2**, signature 2087431582 | [M] `llvm-pdbutil dump -summary` and `pdb2yaml -pdb-stream` |
| Public PDB, DBI stream | age **1** | [M] `llvm-pdbutil pdb2yaml -dbi-stream` |
| Public PDB SHA-256 | `BA2314D08174FEAA20CEA98745CC67BF07CD1586C08EAAA7D13756EDDAB84B5D`, 28,151,808 bytes, flagged "stripped" | [M] |

**Age difference.** The image's CodeView record says age 1, and the PDB info stream says age 2. The PDB's DBI stream also says age 1, which matches the image. So the image and the PDB do correspond: the GUID matches, and the age matches in the DBI stream. [M]

Why the info-stream age is one higher is **not established from documentation here**. One plausible explanation is that the info-stream age goes up when a PDB is rewritten, for example when private data is stripped to make the public PDB. [A] Lookups by GUID and age use the image's value (age 1), and the symbol-server download with age 1 succeeded. [M]

### Symbols found

Section 1 (`.text`) starts at RVA `0x1000`. Each RVA below is `0x1000` plus the offset that `llvm-pdbutil dump -publics` gives as `0001:<offset>`. [M]

The names come from the public PDB. Public symbols give a decorated name, from which a parameter list can be derived, but they **do not verify the signature or the behaviour**. Calling convention, parameter meaning, enumeration sizes and side effects are all unverified. [A]

| Undecorated name (from `undname`) | RVA | Seen in reference |
|---|---|---|
| `protected: static long __cdecl CFSFolder::_GetSize(class CFSFolder *, struct _ITEMID_CHILD const __unaligned *, struct IDFOLDER const __unaligned *, struct tagPROPVARIANT *)` | `0x76C60` | Windhawk mod, Folder Size Lite, Everything Folder Size Column |
| `public: long __cdecl CRecursiveFolderOperation::Prepare(void)` | `0xDF790` | Windhawk mod, Folder Size Lite |
| `public: virtual long __cdecl CRecursiveFolderOperation::Do(void)` | `0xC5E30` | Windhawk mod, Folder Size Lite |
| `public: virtual long __cdecl CDefCollection::Item_GetValue(struct tagITEMKEY const *, enum VALUE_ACCESS_MODE, struct _tagpropertykey const &, struct tagPROPVARIANT *, enum VALUE_STATE *)` | `0x30F7C0` | Windhawk mod, Folder Size Lite |
| `private: long __cdecl CDefCollection::_GetItemProperty(struct IItemStore *, struct tagITEMKEY const *, enum GIPTYPE, struct _tagpropertykey const &, int *, struct tagPROPVARIANT *)` | `0x151DA4` | Windhawk mod, Folder Size Lite |
| `public: virtual long __cdecl CFSFolder::MapColumnToSCID(unsigned int, struct _tagpropertykey *)` | `0x183780` | Windhawk mod, Folder Size Lite |
| `public: virtual long __cdecl CFSFolder::GetDetailsEx(struct _ITEMID_CHILD const __unaligned *, struct _tagpropertykey const *, struct tagVARIANT *)` | `0x1A2520` | Windhawk mod, Folder Size Lite |
| `public: virtual long __cdecl CFSFolder::CompareIDs(__int64, struct _ITEMIDLIST_RELATIVE const __unaligned *, struct _ITEMIDLIST_RELATIVE const __unaligned *)` | `0x2BDF0` | Windhawk mod, Folder Size Lite |
| `public: virtual long __cdecl CFSFolder::GetFormatForDisplayFlags(struct _tagpropertykey const &, enum PROPDESC_FORMAT_FLAGS *)` | `0x3113E0` | Windhawk mod |
| `public: virtual long __cdecl CFSFolderPropertyStore::GetValue(struct _tagpropertykey const &, struct tagPROPVARIANT *)` | `0xB4790` | None; a candidate for the property-store route |
| `public: virtual long __cdecl CFSPropertyStoreFactory::GetPropertyStore(enum GETPROPERTYSTOREFLAGS, struct IUnknown *, struct _GUID const &, void * *)` | `0x1CF260` | None; context only |

Each of these names occurs exactly once in the public symbols. [M]

The public symbols also contain `CFSPropertyStoreFactory::_IsInnateProperty` and `CFSPropertyStoreFactory::_GetInnateStore`. [M] The names suggest that innate properties (`System.Size` is documented as innate; see step 1) come from a separate store, but **the names alone do not show how `System.Size` is produced for folders**. [A]

**Cross-check against an independent published map.** The Windhawk project publishes a per-PDB symbol map, keyed by PDB GUID and age. I downloaded the entry for `F96FC940EF03B2F312193D696A054FC61`, sending only that public module identity, as data only. Its header reads `x86-64_2087431582_9191424`, which matches the PE timestamp and SizeOfImage above. All nine RVAs for the names the Windhawk mod uses are identical to those derived from the PDB here. [M] This cross-checks the RVA arithmetic. It says nothing about whether the functions behave as the references assume. [A]

### Reproducing the static results

Run in a non-elevated PowerShell 7. `$scratch` is any empty scratch folder outside the repository. Nothing here touches a running process.

```powershell
$vs   = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -property installationPath
$msvc = (Get-ChildItem "$vs\VC\Tools\MSVC" | Sort-Object Name | Select-Object -Last 1).FullName
$llvm = "$vs\VC\Tools\Llvm\x64\bin"
$scratch = '<empty scratch folder>'

# Identity of a copy of the module
Copy-Item C:\Windows\System32\windows.storage.dll $scratch\
(Get-Item $scratch\windows.storage.dll).VersionInfo.FileVersionRaw.ToString()
(Get-FileHash $scratch\windows.storage.dll -Algorithm SHA256).Hash
& "$msvc\bin\Hostx64\x64\dumpbin.exe" /headers $scratch\windows.storage.dll   # machine, timestamp, SizeOfImage, sections, RSDS GUID and age

# Public PDB from the Microsoft symbol server (GUID without dashes, then the age in hex)
curl.exe -sS -L -A "Microsoft-Symbol-Server/10.0.0.0" -o $scratch\windows.storage.pdb `
  "https://msdl.microsoft.com/download/symbols/windows.storage.pdb/F96FC940EF03B2F312193D696A054FC61/windows.storage.pdb"
& "$llvm\llvm-pdbutil.exe" dump -summary $scratch\windows.storage.pdb
& "$llvm\llvm-pdbutil.exe" pdb2yaml -pdb-stream -dbi-stream $scratch\windows.storage.pdb | Select-String 'Age|Guid'
& "$llvm\llvm-pdbutil.exe" dump -section-headers $scratch\windows.storage.pdb
& "$llvm\llvm-pdbutil.exe" dump -publics $scratch\windows.storage.pdb > $scratch\publics.txt

# Each symbol: find the decorated name, read "addr = 0001:<offset>" on the next line, RVA = 0x1000 + offset
Select-String -Path $scratch\publics.txt -Pattern '`\?_GetSize@CFSFolder@@' -Context 0,1
& "$msvc\bin\Hostx64\x64\undname.exe" '?_GetSize@CFSFolder@@KAJPEAV1@PEFBU_ITEMID_CHILD@@PEFBUIDFOLDER@@PEAUtagPROPVARIANT@@@Z'

# Independent cross-check (data only)
curl.exe -sS -o $scratch\map.txt "https://ramensoftware.github.io/windhawk-mod-symbol-cache/explorer-details-better-file-sizes/pdb_F96FC940EF03B2F312193D696A054FC61.txt"
```

The decorated names searched for are:

- `?_GetSize@CFSFolder@@`
- `?Prepare@CRecursiveFolderOperation@@`
- `?Do@CRecursiveFolderOperation@@`
- `?Item_GetValue@CDefCollection@@`
- `?_GetItemProperty@CDefCollection@@`
- `?MapColumnToSCID@CFSFolder@@`
- `?GetDetailsEx@CFSFolder@@`
- `?CompareIDs@CFSFolder@@`
- `?GetFormatForDisplayFlags@CFSFolder@@`
- `?GetValue@CFSFolderPropertyStore@@`
- `?GetPropertyStore@CFSPropertyStoreFactory@@`

### Finding: `GetFileVersionInfoW` depends on the caller's manifest

`GetFileVersionInfoExW` with `VerQueryValueW(L"\\")` reported **6.2.26100.10068** for both `windows.storage.dll` and `kernel32.dll` when called from the spike's unit-test executable. That executable has no `supportedOS` compatibility manifest. PowerShell reports 10.0.26100.10068 for both files. [M]

Reading the `VS_FIXEDFILEINFO` directly from the file's `RT_VERSION` resource, with the file loaded as a data file only, reports **10.0.26100.10068** from the same test executable. [M] The `VS_VERSIONINFO` layout is documented under [VS_VERSIONINFO](https://learn.microsoft.com/en-us/windows/win32/menurc/vs-versioninfo). [D]

The spike's module-identity check therefore reads the resource directly, so the result does not depend on the host process's manifest. The test that shows this is `FileVersionOfSystemModuleIsReadable` in `tests/explorer-spike/core-tests/test_identity_guards.cpp`. [M]

I did not find a Microsoft page stating that `GetFileVersionInfoW` is affected by the compatibility manifest. The observation is measured only. [M]

## Step 1: supported routes

Verdicts: **documented as not applicable**, **plausible, needs a VM test**, or **unknown**. Nothing here was tried at runtime. "Does not work" is not claimed for any route.

| Route | What the documentation says | Verdict |
|---|---|---|
| `IColumnProvider` (column handler) | "Support for **IColumnProvider** has been removed as of Windows Vista. The Windows property system is used in its place." [D] [IColumnProvider](https://learn.microsoft.com/en-us/windows/win32/api/shlobj/nn-shlobj-icolumnprovider). The handler table also says "Support for column provider handlers was removed in Windows Vista." [D] [Creating Shell Extension Handlers](https://learn.microsoft.com/en-us/windows/win32/shell/handlers) | **Documented as not applicable** |
| Property handler (`IPropertyStore` registered under `PropertySystem\PropertyHandlers\<.ext>`) | "Property handlers are always associated with specific file types" [D] [Initializing Property Handlers](https://learn.microsoft.com/en-us/windows/win32/properties/building-property-handlers-property-handlers). Registration is keyed by file name extension, `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\PropertySystem\PropertyHandlers\.recipe` [D] [Registering and Distributing Property Handlers](https://learn.microsoft.com/en-us/windows/win32/properties/prophand-reg-dist). File folders have no extension to register under. | **Documented as not applicable** for the extension-keyed registration |
| Property handler registered on the `Directory` object type (`HKCR\Directory\ShellEx\PropertyHandler`) | The handler-names table lists "Metadata, IPropertyStore, **PropertyHandler**" as a single-instance handler subkey [D] [handlers](https://learn.microsoft.com/en-us/windows/win32/shell/handlers). The "Predefined Shell Objects" table lists only Shortcut Menu, Property Sheet and Verbs as possible handlers for `Directory` [D] (same page). DirSize for Explorer registers here [S]. Its changelog calls it "a single machine-wide property-handler slot" [S]. | **Plausible, needs a VM test** |
| Whether any property handler may supply `System.Size` | `System.Size` is "The system-provided file system size of the item, in bytes", `IsInnate = true` [D] [System.Size](https://learn.microsoft.com/en-us/windows/win32/properties/props-system-size). "System.Size is an innate property provided by the file system" [D] [typeInfo](https://learn.microsoft.com/en-us/windows/win32/properties/propdesc-schema-typeinfo). "If a property is marked as IsInnate, the property system does not store that property in the property handler" [D] [Initializing Property Handlers](https://learn.microsoft.com/en-us/windows/win32/properties/building-property-handlers-property-handlers). The documentation does not say whether a handler's value for an innate property is read or ignored. | **Unknown**; the documentation points against it; covered by the VM test above |
| `IShellFolder2::GetDetailsEx` | Describes how a folder returns detail values for its own items [D] [GetDetailsEx](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nf-shobjidl_core-ishellfolder2-getdetailsex). Supplying it means implementing the folder, that is, a namespace extension, which the spec rejects for ordinary folders (§8). | **Documented as not applicable** to ordinary filesystem folders |
| `IColumnManager` | "Exposes methods that enable inspection and manipulation of columns in the Windows Explorer Details view." Its methods get and set which columns appear and their state; none supplies item values [D] [IColumnManager](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nn-shobjidl_core-icolumnmanager). | **Documented as not applicable** to supplying values |
| Property description schema (`.propdesc`, `PSRegisterPropertySchema`) | Describes properties: type, display and flags [D] [typeInfo](https://learn.microsoft.com/en-us/windows/win32/properties/propdesc-schema-typeinfo). It supplies no values. A new property would be a new column, not the native Size column. | **Documented as not applicable** |
| Cloud storage provider item properties (`StorageProviderItemProperties.SetAsync`) | "Sets custom property values of a storage item" for a Cloud Storage Provider item [D] [StorageProviderItemProperties](https://learn.microsoft.com/en-us/uwp/api/windows.storage.provider.storageprovideritemproperties). Custom properties only, and only for items of a registered sync provider. | **Documented as not applicable** to `System.Size` on ordinary folders |
| Refresh after a value arrives: `SHChangeNotify(SHCNE_UPDATEITEM, …)` | "An existing item (a folder or a nonfolder) has changed, but the item still exists and has not been renamed." `SHCNF_FLUSHNOWAIT` "should begin delivering notifications … but should return as soon as the notification process has begun" [D] [SHChangeNotify](https://learn.microsoft.com/en-us/windows/win32/api/shlobj_core/nf-shlobj_core-shchangenotify). This is a refresh mechanism, not a value source. | **Plausible, needs a VM test** (gate 2) |

### VM tests the verdicts call for (observations only)

These describe what a Session 2 test must **observe**. They do not describe how to register or load anything, which is outside this document.

1. **Property handler on `Directory`.** In Details view of a test folder that contains mock-fixture subfolders, does the native Size cell of any subfolder show the handler's mock value?
   - Record whether the handler is created at all, in which processes, and for which items.
   - Record whether the Size column sorts by the value.
   - Record whether a real zero shows as "0 KB" and a missing value stays blank.
   - Record whether other folder columns or other installed property handlers change.
   - Record everything that differs from an unmodified VM.
2. **Refresh.** After a value becomes available later, does one `SHCNE_UPDATEITEM` for that folder's path make the visible Size cell update, without a manual F5?
   - Does it also re-sort when the view is sorted by Size?
   - Does it trigger further requests, which would be a feedback loop?
3. **Innate-property behaviour.** If the handler is created, does Explorer ask it for `System.Size` at all?
   - Record whether a request for `System.Size` arrives at the handler, using the handler's own log written from a background thread.

All three: **[NR]**.

## Step 2: reference study

I read each project to understand its behaviour. **No code was copied, adapted or translated from any of them.** I fetched each project into an isolated scratch folder and did not build, install or run any of them.

### Provenance

| Project | Repository | Commit (HEAD when read) | Commit date | Licence at that commit |
|---|---|---|---|---|
| Better file sizes in Explorer details (Windhawk mod) | https://github.com/ramensoftware/windhawk-mods, file `mods/explorer-details-better-file-sizes.wh.cpp` | `3c8f043569ef635470b94b8c7be3ea34b767d6f1` | 2026-11-28 | **No repository licence file** at the root at this commit [S]. The file header states: "Source code is published under The GNU General Public License v3.0." [S] There is no "or later" wording. Mod version 1.6, author m417z |
| Folder Size Lite | https://github.com/cedgeremek/folder-size-lite | `57b3b9914eb8c74f9fb5d47879e49a95245d2306` | 2026-10-30 | `LICENSE.txt` is GPL version 3 [S]. Source headers say "GPL-3.0" [S]. Bundles MinHook v1.3.4 under its BSD-style licence (`vendor/minhook/LICENSE.txt`) [S]. Its `THIRD-PARTY.md` says its hooks are adapted from the Windhawk mod at commit `c89e4f4b2c154f31a7b6f5f80a164b2f24a288f6` [S] |
| DirSize for Explorer | https://github.com/ducky0518/dir-size-for-explorer | `0d5ec6184bb6108ceadacd321cdb132b8b28371c` | 2026-07-14 | `LICENSE` is MIT, "Copyright (c) 2026 Repo owner" [S]. Source files carry no headers [S]. Depends on Microsoft Detours and SQLite through vcpkg [S] |
| Everything Folder Size Column | https://github.com/NathanOtano/everything-folder-size-column | `1884bc929852322766fcfd07fc8c4af61922d9ec` | 2026-08-01 | `LICENSE` is GPL version 3 [S]. `NOTICE.md` says it adapts code from the Windhawk mod and bundles MinHook 1.3.4 under BSD 2-Clause [S]. It depends on the proprietary Everything program at runtime [S] |
| Microsoft Detours | https://github.com/microsoft/Detours | tag `v4.0.1` = `e4bfd6b03e50de46b47abfbd1e46b384f0c5f833` | 2018-04-06 | `LICENSE.md` is MIT, "Copyright (c) Microsoft Corporation" [S]. The per-file headers carry only "Copyright (c) Microsoft Corporation. All rights reserved." and no other licence [S]. See `THIRD-PARTY-NOTICES.md` |
| SwiftList | https://github.com/SwiftList/SwiftList | not read | — | Not studied: an indexing reference for Phase 0B, not an Explorer integration |
| Folder Size for Windows | https://sourceforge.net/projects/foldersize/ | not read | — | Not studied in this session; historical |

**Licence observation for the maintainer (open, not resolved).** The Windhawk mod's notice says "GNU General Public License v3.0" with no "or later", and its repository has no licence file. This project is `GPL-3.0-or-later`. If code from the mod, or from Folder Size Lite or Everything Folder Size Column (both state they adapt code from it), were ever copied in, its "v3.0" terms might limit how the combined work can be licensed. Nothing has been copied. The question is recorded in ADR-002 as an open point.

### Per-project findings

All statements in this subsection are **[S]**: read from source at the commits above, not executed.

#### Windhawk mod (`explorer-details-better-file-sizes.wh.cpp`)

- **What it intercepts.** It intercepts the functions in the symbol table above, through Windhawk's symbol-hooking helper.
  - `CFSFolder::_GetSize`: it calls the original, and if the result is `S_OK` with `VT_EMPTY`, it fills `VT_UI8`.
  - `CRecursiveFolderOperation::Prepare` and `::Do`: it only sets thread flags so that `_GetSize` is left unmodified during copy operations.
  - `CDefCollection::Item_GetValue` and `::_GetItemProperty`: its comment says that when the view only looks up the cached size, it "takes the size from the item's WIN32_FIND_DATA, which has no size for folders", so it re-requests extraction.
  - `CFSFolder::CompareIDs`: replaced only when its "mix folders and files" sort option is on. `MapColumnToSCID` and `GetDetailsEx` are resolved for use inside that comparison.
  - `CFSFolder::GetFormatForDisplayFlags`: only for a display-unit option.
  - Outside `windows.storage.dll`: `RegQueryValueExW` in `kernelbase.dll`, `PSFormatForDisplayAlloc`/`PSFormatForDisplay`, `PSStrFormatByteSizeW`/`PSStrFormatKBSizeW` (by ordinals 421 and 422 of `propsys.dll`), `LoadStringW` and `SHOpenFolderAndSelectItems`, each tied to an optional feature.
- **How it finds functions.** By symbol name, through Windhawk's runtime symbol resolution.
- **How it gets the size.** Synchronously inside the `_GetSize` hook. It either queries Everything's IPC, or walks the folder recursively (`CalculateFolderSize`), with a per-folder cache that it clears after one second of inactivity or a change of folder. This blocks Explorer's thread on I/O, which this project's spec (§8) forbids.
- **Sorting and refresh.** It returns `VT_UI8` and relies on native sorting. A custom comparison is used only for mixed sorting. I found no refresh notification on the size path.
- **Loading and process scope.** It is loaded by the Windhawk engine. Its header says `@include *` with an exclusion list, so it targets every process that is not excluded, including other programs' file dialogs.
- **Unrecognised build.** If symbol hooking fails, `Wh_ModInit` returns false and the mod does not activate.

#### Folder Size Lite

- **What it intercepts.** The same eight `windows.storage.dll` functions as the Windhawk mod, without `GetFormatForDisplayFlags`, through MinHook. Its comparison treats "unknown" as a category below known sizes rather than as zero.
- **How it finds functions.** It reads RVAs from an `.ini` map. The map is prepared by a PowerShell script that downloads the Windhawk symbol-map entry for the module's PDB identity. Before writing the map, the script checks that the entry's header matches the image timestamp and size, and that each RVA lies in an executable section. The map is cached per user, so later runs work offline.
- **How it gets the size.** The hook calls `cache->Query(path)`. That takes a mutex, scans up to 512 entries, and queues a background scan on a miss; it never scans in the hook. Building the path uses `SHCreateItemWithParent` and `GetDisplayName(SIGDN_FILESYSPATH)` on the hook thread.
- **Refresh.** After a scan, the background worker calls `SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, …)` for each path and `SHCNE_UPDATEDIR` for each parent, throttled to every 500 ms.
  - Its README says "Click it again after scanning if Explorer retains its previous order". Re-sorting after a late value is therefore not automatic in its own testing. (This is the project's own report, not reproduced here.)
- **Loading and process scope.** It is a COM context-menu handler (`IShellExtInit` and `IContextMenu`). Hooks are installed when the menu handler is initialised inside a process whose image path equals `%WINDIR%\explorer.exe`, and the user has enabled it from the menu (a manual action). The menu handler can load in other processes, but hooks are refused there.
  - Its README says per-user registration "did not appear on the tested PC", so it needed machine-wide registration.
  - The DLL pins itself and is never unloaded. Disabling stops the hooks, but the DLL stays mapped until Explorer exits.
- **Unrecognised build.** With no matching map, it refuses to activate. It also refuses if a Windhawk module is present in the process.

#### DirSize for Explorer

- **What it intercepts** (through Detours):
  1. `NtQueryDirectoryFile` in `ntdll.dll`, rewriting `EndOfFile` and `AllocationSize` of directory entries in every directory listing in the process;
  2. `IPropertyStore::GetValue`, by taking vtable slot 5 of the store returned by `SHGetPropertyStoreFromParsingName(L"C:\\Windows")` and detouring that function;
  3. `IPropertyDescription::FormatForDisplay`, vtable slot 22 of the description for `PKEY_Size`.
- **Spec conflict.** Hook 1 changes filesystem metadata seen by all callers in the process, which this project's spec rejects. The project's own changelog records that this once rewrote sizes seen by backup tools, sync clients and installers through file dialogs.
- **How it finds functions.** By export (`GetProcAddress`) and by COM vtable slot position. It uses no symbols and no build check.
- **How it gets the size.** Synchronously in the hook: an in-memory cache, then a read-only SQLite query on a miss, plus `GetFileAttributesW` in the property-store hook.
- **Refresh.** Only from its context-menu handler (`SHCNE_UPDATEDIR`).
- **Loading and process scope.** It registers three COM classes:
  - a property handler on `Directory\ShellEx\PropertyHandler`;
  - context-menu handlers on `Directory` and `Folder`;
  - an icon overlay identifier under `ShellIconOverlayIdentifiers`, which its source calls a "dummy icon overlay to force DLL load at Explorer startup".

  Hooks are installed only when the process image *file name* is `explorer.exe`; the directory is not compared. The DLL pins itself after hooking. Its installer restarts Explorer.
- **Unrecognised build.** It has no build check.

#### Everything Folder Size Column

- **What it intercepts.** Only `CFSFolder::_GetSize`, through MinHook.
- **How it finds functions.** At runtime inside Explorer, with DbgHelp `SymLoadModuleExW` and a symbol path pointing at the Microsoft symbol server, caching the PDB in its install folder.
- **How it gets the size.** A non-blocking cache lookup that queues misses to one worker. The worker queries Everything with a 150 ms limit and sends `SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW | SHCNF_FLUSHNOWAIT)` on success. The hook also calls `GetFileAttributesW`, which is disk access on the hook thread.
- **Loading and process scope.** **External injection**: a per-user watcher executable opens `explorer.exe` and loads the DLL with `VirtualAllocEx`, `WriteProcessMemory` and `CreateRemoteThread(LoadLibraryW)`. The DLL refuses to initialise outside `%WINDIR%\explorer.exe` and pins itself.
- **Unrecognised build.** If symbol resolution fails, no hook is installed.

**External injection is not approved for this project** (decisions log, 2026-11-28; Phase 0A brief, "Standing decisions"). It is recorded here as an observation only and is **not a candidate**.

### Candidate load points seen in the references (observations; none selected)

| Load point | Seen in | Documented trigger | Notes |
|---|---|---|---|
| Context-menu handler (`ContextMenuHandlers` on `Directory`, `Folder`, `Directory\Background`) | Folder Size Lite, DirSize | "Called before a file's shortcut menu is displayed" [D] [handlers](https://learn.microsoft.com/en-us/windows/win32/shell/handlers) | Needs a user action. The spec (§8) accepts this for the research prototype only. Also loads in other processes that show shell menus [S] (Folder Size Lite's comments) |
| Icon overlay identifier (`ShellIconOverlayIdentifiers`) | DirSize | `GetOverlayInfo` "is first called during initialization" [D] [How to Implement Icon Overlay Handlers](https://learn.microsoft.com/en-us/windows/win32/shell/how-to-implement-icon-overlay-handlers). "Icon overlay handlers are not reloaded" by `SHCNE_ASSOCCHANGED` [D] [SHChangeNotify](https://learn.microsoft.com/en-us/windows/win32/api/shlobj_core/nf-shlobj_core-shchangenotify) | When and in which processes it loads is **[NR]**. The number of overlay slots is limited by the system; this is widely reported but I did not find it on the pages read, so it is unverified [A] |
| Property handler on `Directory` | DirSize | Not documented for `Directory` (see step 1) | Also the supported-route test above. Which processes create it is **[NR]** |
| Windhawk engine | Windhawk mod | Not a registered shell extension | Out of scope: the product must not require Windhawk (SPEC §1) |
| External injection by a watcher process | Everything Folder Size Column | — | **Not approved; not a candidate** |

No load point is selected. Whether any registered-extension route loads code into the interactive Explorer without a user action, and only there, is **[NR]** (gate 3).

## Host-side spike scaffolding (no Explorer involvement)

`tests/explorer-spike/core` and `core-tests` contain host-testable pieces:

- a bounded cache that never waits;
- a deduplicating bounded request queue;
- a background worker with cancellation;
- a mock backend with immediate, delayed, hung and disconnected modes;
- module-identity checks (SHA-256, file version, bounds-checked PE parsing, an empty allow-list);
- activation guard functions.

Unit-test results measured on the host:

- all 34 tests pass in Debug and Release [M];
- with a hung backend, 20,000 lookups took a mean of 4.0 µs and a maximum of 43 µs in Debug, and a mean of 0.36 µs and a maximum of 11 µs in Release [M].

The lookup timings were measured in a test process, not in Explorer, so they are not evidence for gate 4. [A]

No Explorer adapter exists. Gates 1 to 4 are **[NR]**.
