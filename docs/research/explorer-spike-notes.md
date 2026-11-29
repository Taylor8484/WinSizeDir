# Phase 0A Explorer spike: notes

Status:
- Steps 1 to 3 of the Phase 0A brief (supported routes, reference study, static study of the target module) were done on the development host on 2026-11-29.
- Session 2 in the virtual machine, the same day, repeated the static study for the guest's module and wrote the adapter, runbook and way-out commands.
- Gates 1 to 4 are **not run**.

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

### Guest module 10.0.26100.9444 (virtual machine, Session 2)

Done on 2026-11-29 inside the Hyper-V guest from a non-elevated session, on a file copy in a scratch folder. No process was opened or attached. Same tools and commands as above, with the GUID and age below.

| Field | Value | How obtained |
|---|---|---|
| File version | 10.0.26100.9444 (`FileVersionRaw`); the `FileVersion` string reads 10.0.26100.9278 | [M] |
| SHA-256 | `CF4793B9E7570F1C6621515D634E2FEE115B51F6009A19E0D1A5D24CEFB55703`, identical for the copy and the original; matches `docs/dev-environment.md` | [M] |
| File size | 9,158,096 bytes | [M] |
| Machine | x64 (`0x8664`) | [M] `dumpbin /headers` |
| PE TimeDateStamp | `0x3511E482` (decimal 890365058) | [M] |
| SizeOfImage | `0x8AE000` (decimal 9101312) | [M] |
| DLL characteristics | `0x4160`: high-entropy VA, dynamic base, NX compatible, Control Flow Guard | [M] |
| `.text` | virtual address `0x1000`, virtual size `0x688BCC` | [M] |
| `.rdata` | virtual address `0x68B000` | [M] `llvm-pdbutil dump -section-headers` |
| CodeView record | `RSDS`, GUID `{EF42E52B-BA15-CEFD-A22C-B070B2FB6988}`, age 1, `Windows.Storage.pdb` | [M] |
| Public PDB | info stream: same GUID, age 2, signature 890365058. DBI stream: age 1. 27,979,776 bytes, stripped, SHA-256 `441CEAC7DB778F8A0C9339E7096F7DCF09A53753649CC99F5E2D8173B27A88FB` | [M] |

The age pattern (1 in the image and the DBI stream, 2 in the info stream) is the same as for the host module.

PDB URL: `https://msdl.microsoft.com/download/symbols/windows.storage.pdb/EF42E52BBA15CEFDA22CB070B2FB69881/windows.storage.pdb`

| Undecorated name | Guest RVA (9444) | Host RVA (10068) |
|---|---|---|
| `CFSFolder::_GetSize` | `0x716A0` | `0x76C60` |
| `CRecursiveFolderOperation::Prepare` | `0x1369A8` | `0xDF790` |
| `CRecursiveFolderOperation::Do` | `0x136450` | `0xC5E30` |
| `CDefCollection::Item_GetValue` | `0x319C40` | `0x30F7C0` |
| `CDefCollection::_GetItemProperty` | `0x12E3E4` | `0x151DA4` |
| `CFSFolder::MapColumnToSCID` | `0x178C80` | `0x183780` |
| `CFSFolder::GetDetailsEx` | `0x19D1D0` | `0x1A2520` |
| `CFSFolder::CompareIDs` | `0x6BD00` | `0x2BDF0` |
| `CFSFolder::GetFormatForDisplayFlags` | `0x31B6D0` | `0x3113E0` |
| `CFSFolderPropertyStore::GetValue` | `0x9A800` | `0xB4790` |
| `CFSPropertyStoreFactory::GetPropertyStore` | `0x1DB680` | `0x1CF260` |

- Each name occurs exactly once, and its full decorated name is identical to the host module's. [M]
- Every RVA differs between the two builds. [M]
- **Cross-check.** The published Windhawk map for `EF42E52BBA15CEFDA22CB070B2FB69881` (data only; only the public PDB identity was sent) has header `x86-64_890365058_9101312`, matching the timestamp and SizeOfImage. All nine of its RVAs equal the ones derived here. [M]

**vftables** (section 3, `.rdata`, RVA = `0x68B000` + offset):

- `??_7CFSFolderPropertyStore@@6BIPropertyStore@@@` at `0x6A24C8`
- `??_7CFSFolderPropertyStore@@6BIObjectWithClassIdentity@@@` at `0x6A24A8`
- 41 `??_7CFSFolder@@6B…@` vftables from `0x6EF5E8` to `0x6EFCE8`, among them:
  - `IShellFolder2` at `0x6EF9E8`
  - `IPersistFolder3` at `0x6EF880`
  - `CAggregatedUnknown` at `0x6EFCE8` [M]

The adapter uses these to check, at runtime, that an object pointer it would dereference has the expected type. Which `CFSFolder` vftable is at offset 0 of the pointer `_GetSize` receives is not known; an observe-only run records it **[NR]**.

To list them:

```powershell
# after "dump -publics" into $scratch\publics.txt
Select-String -Path $scratch\publics.txt -Pattern '`\?\?_7CFSFolder(PropertyStore)?@@6B' -Context 0,1
```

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
- module-identity checks (SHA-256, file version, bounds-checked PE parsing, and an allow-list that was empty at the end of Session 1);
- activation guard functions.

Unit-test results measured on the host:

- all 34 tests pass in Debug and Release [M];
- with a hung backend, 20,000 lookups took a mean of 4.0 µs and a maximum of 43 µs in Debug, and a mean of 0.36 µs and a maximum of 11 µs in Release [M].

The lookup timings were measured in a test process, not in Explorer, so they are not evidence for gate 4. [A]

## Session 2 (virtual machine): adapter and runbook, before any load

Status on 2026-11-29: the adapter, runbook and way-out commands are written and build. **Nothing has been registered or loaded into Explorer.** Gates 1 to 4 are **[NR]**: the first load waits for the maintainer to confirm a checkpoint, the crash-dump key, a Windows Update pause and the user accounts.

Build evidence, measured in the guest:
- `pwsh -NoProfile -File tests\explorer-spike\spike.ps1 all` exits 0 [M]:
  - 34 files are clang-format clean;
  - Debug and Release both build, including `foldersize-spike.dll`;
  - 34 of 34 unit tests pass in each configuration;
  - clang-tidy is clean on 19 files.
- `dumpbin` on the Debug DLL [M]:
  - it exports only `DllGetClassObject` and `DllCanUnloadNow`;
  - it has CFG, CET compatibility, high-entropy ASLR and NX;
  - it imports only `SHELL32`, `ole32`, `KERNEL32`, `bcrypt` and `ADVAPI32`.
- With a hung backend, the unit tests measured 20,000 lookups: a mean of 4.0 µs and maximum of 65.5 µs in Debug; a mean of 0.34 µs and maximum of 15.8 µs in Release [M]. These were measured in a test process, not in Explorer.

Design choices that a load will test (all **[A]** until then):

| Choice | Why |
|---|---|
| One DLL, three CLSIDs, one route registered per run | Change one thing per run; the supported route (2b) is tested with no hook installed |
| `DllGetClassObject` refuses outside `%WINDIR%\explorer.exe` | Gate 3 decision (2026-11-29): may be mapped elsewhere, must stay inert there |
| Activation on its own thread, never in `DllMain` | §8: nothing loader-lock-sensitive |
| Observe-only by default (`serve=off`) | A hook may change a value only after its signature and object type have been seen |
| A vftable check before any dereference | The object pointer is read only as one pointer-sized field and compared with the allow-listed vftable RVA; only on a match is it used as a COM object |
| Hooks call the original and replace only a successful `VT_EMPTY` | Files and non-fixture folders keep Explorer's own result |
| Private heap for the DLL's `operator new` | `DetourUpdateThread` allocates while other threads are suspended; a suspended thread holding the process-heap lock would deadlock Explorer. Hooks are also installed before the DLL starts any thread of its own |
| Crash-loop breaker (`armed.txt`) | After an unplanned Explorer exit, the restarted shell stays unmodified |
| Paths outside `C:\FolderSizeSpike\` only counted | Logs contain no real file names |
| No `extract-hooks` implementation | `CDefCollection` hooks are added only if gate 2 shows the view uses cached find data |

Baseline facts read in the guest (non-elevated `vm.ps1 status`) [M]:
- `HKLM\SOFTWARE\Classes\Directory\ShellEx\PropertyHandler` is empty, so the route 2b test does not displace another handler.
- Nine overlay identifiers are registered (seven OneDrive, EnhancedStorageShell, Offline Files). A tenth named `FolderSizeSpike` sorts within the first 15.
- One Explorer process, image path `C:\WINDOWS\Explorer.EXE`.

The runbook with every run, its pass criterion and the way out is `tests/explorer-spike/README.md`.

## Session 2 (virtual machine): runs

All runs: Hyper-V guest, OS build 26300.9457, `windows.storage.dll` 10.0.26100.9444, SHA-256 `CF4793B9E7570F1C6621515D634E2FEE115B51F6009A19E0D1A5D24CEFB55703`, `explorer.exe` 10.0.26100.9444. Mock data only. Everything in this section is **[M]** (observed in the guest) unless marked otherwise.

Conditions that differ from the written routine:

- No Hyper-V checkpoint was confirmed before the first load (maintainer decision, 2026-11-29; see `docs/decisions-log.md`).
- During the session the maintainer set User Account Control to "never notify" (`ConsentPromptBehaviorAdmin=0`, `EnableLUA=1`). Explorer and the runbook's non-elevated commands still run with the filtered token; elevated commands no longer prompt. This is a deviation from "leave security defaults on" and applies to every run from R2 onward.
- Memory Integrity is not running in the guest.

How the runs were driven and read: folder windows were opened and refreshed through the `Shell.Application` automation object, and the Size cells were read through UI Automation (`ValuePattern` of each list item's `Size` child). The manual load (a folder context menu) was triggered by asking the view's own folder item for its verbs, which builds the context menu inside Explorer. No keyboard or mouse input was used.

### Way out, elevated branch

`way-out.cmd` run elevated with nothing registered: the registry removals and the holder check ran, but **Explorer did not come back by itself** after `taskkill /f`. It was started again from a non-elevated shell. The script's elevated branch therefore always needs the manual start it prints (Task Manager, *Run new task*, `explorer.exe`, administrator box unticked). Result: **pass with that limitation**.

### Runbook defect found and fixed

`vm.ps1 unregister` removed only the first route it looked at and then stopped with an error: a local variable `$clsid` shadowed the `$Clsid` table (PowerShell variable names are case-insensitive). After the first R1 unregister, the `Directory\ShellEx\PropertyHandler` value stayed behind for about three minutes, pointing at a CLSID that no longer existed. Fixed by renaming the local; the next unregister left no spike key (checked with an elevated `status` and a direct read of the `Approved` values).

### R1: supported route 2b (property handler on `Directory`): **fail**

- Adapter Release DLL SHA-256 `EB17B86F5D7D84EDD03540196471C4A38DBE591ACD088DAF6870134933D4F563`; `register -Route property-handler`; `opt-in -Candidate none -Serve`; `restart-explorer`.
- `C:\FolderSizeSpike` opened in Details view (view mode 4), refreshed, both in a window hosted by the shell process and in one hosted by a separate `explorer.exe /factory,… -Embedding` process.
- Size cells of every folder stayed blank. No process loaded the DLL (`tasklist /m`), and no adapter log was created, so Explorer never instantiated the handler for these folders.
- Scope of this result: the handler was registered at `HKLM\SOFTWARE\Classes\Directory\ShellEx\PropertyHandler`. The documented registration point for property handlers is keyed by file-name extension under `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\PropertySystem\PropertyHandlers` [D, not re-read this session], which has no entry form for a folder. That location was **not** tested.

### R2: property store, observe only: **pass**

- Same DLL; `register -Route context-menu`; `opt-in -Candidate property-store`.
- After the context-menu load, only `explorer.exe` (the shell process) held the DLL. Activation log: identity matched the allow-list, `CFSFolderPropertyStore::GetValue` at RVA `0x9A800` in an executable section, hooks installed, Explorer stayed up.
- 20 `System.Size` calls observed, every one on an object whose vftable RVA is `0x006A24C8` (the allow-listed value). Folders answer `S_OK` with **`VT_NULL` (vt=1)**, not `VT_EMPTY`; the four fixture files answer `VT_UI8` (vt=21).
- Hook duration over those 20 calls: mean 2 µs, maximum 6 µs.

### R3: property store, serve: **pass on the third build**

| Build (Release DLL SHA-256) | Change | Outcome |
|---|---|---|
| `170F8FCB…D0F4F5F5` | `VT_NULL` treated as blank, as R2 showed | Nothing served: `path-failed=8`. The hook could not obtain the item's path |
| `445F6F5A…FDB01CC7` | Fallback keys and a diagnostic observation per failed key | Nothing served. The diagnostics showed the store answers `System.ParsingPath`, `System.ItemPathDisplay` and `System.FileName` with `S_OK` and **`VT_BSTR` (vt=8)**; the code accepted only `VT_LPWSTR` |
| `69E9F92DFE002390AA1719090F894BEF833C6FFD53FC05DF1E651902151195B6` | `VT_BSTR` accepted | **Served** |

Size column read from the view with the third build:

| Folder | Mock size | Size cell |
|---|---|---|
| `Small` | 1,234 bytes | `2 KB` |
| `Medium` | 5 MiB | `5,120 KB` |
| `Large` | 3 GiB | `3,145,728 KB` |
| `Huge` | 2 TiB | `2,147,483,648 KB` |
| `Zero` | 0 bytes | `0 KB` |
| `Unlisted`, `Files`, `Many` | none | blank |

Log for that run: `store: size-calls=13 blank=13 path-failed=0 served=5`, `refresh-sent=5`. Each of the five folders was first answered blank and queued, a refresh was sent when the value arrived, and the next request for it was served, so the cells filled in after the view had already drawn. Hook duration over 13 calls, now including the path lookup: mean 19 µs, maximum 98 µs.

Gate 1 (a mock size appears in the native Size column) is met by the property-store candidate for this module identity. Route 2b did not work as registered; the `_GetSize` candidate (R4, R5) was not run because the order in the runbook stops at the first candidate that serves.

### Gate 2 on the property-store candidate: **fail (sorting)**

With R3's build serving through `CFSFolderPropertyStore::GetValue`, the values were displayed but sorting by Size left the folders in name order, ascending and descending. The sorting method itself was checked with a name-descending sort, which did reorder the view. The property-store hook alone therefore does not give numeric folder sorting, and the `_GetSize` candidate was run next. (The runbook said to run R4 only if R3 failed gate 1; it was run because R3 failed gate 2.)

### R4: `_GetSize`, observe only: **pass**

- DLL `69E9F92D…151195B6`, `opt-in -Candidate get-size`. Hooks on `CFSFolder::_GetSize` (`0x716A0`), `CRecursiveFolderOperation::Prepare` (`0x1369A8`) and `::Do` (`0x136450`) installed; Explorer stayed up.
- 32 calls, all `S_OK` with `VT_EMPTY`, all on an object whose first vftable RVA is **`0x006EFCE8`**. That is the public symbol `??_7CFSFolder@@6BCAggregatedUnknown@@@` recorded in the symbol study above.
- Consequence for the code: the pointer `_GetSize` receives is the `CFSFolder` object, not a COM interface pointer, and its first vftable is not `IUnknown`. The draft would have called `QueryInterface` through it. The hook now searches the first 41 pointer-sized slots of the verified object (the public PDB has 41 `CFSFolder` vftables) for the `IShellFolder2` vftable (`0x6EF9E8`) and uses the address of that slot as the interface pointer; if it is not found, the path lookup fails and nothing is served.
- Hook duration, observe only: mean under 1 µs, maximum 5 µs over 32 calls.

### R5: `_GetSize`, serve: **pass**

- Release DLL SHA-256 `B9E05006099899E2E80C2E381E7629537A292ECCF7E5A81ECC54F2E510D66023` (`cfsFolderObjectVftable = 0x6EFCE8`, `cfsFolderShellFolder2Vftable = 0x6EF9E8`); context-menu route; `opt-in -Candidate get-size -Serve`.
- Same Size cells as in R3 (`Small` 2 KB, `Medium` 5,120 KB, `Large` 3,145,728 KB, `Huge` 2,147,483,648 KB, `Zero` 0 KB; `Unlisted`, `Files`, `Many` blank). `path-failed=0`, `vftable-unverified=0`.

### Gate 2 on the `_GetSize` candidate

| Check | Result | Evidence |
|---|---|---|
| Numeric sort, descending | **pass** | `Huge`, `Large`, `Medium`, `Small`, `Zero`, then the blank folders (`Files`, `Many`, `Unlisted`) in name order |
| Numeric sort, ascending | **pass** | blank folders first, then `Zero`, `Small`, `Medium`, `Large`, `Huge` |
| Blank versus zero | **pass** | `Zero` shows `0 KB` and sorts above the blank folders in descending order; `Unlisted` stays blank |
| Files unchanged | **pass** | `Files\*.bin` show `0 KB`, `1 KB`, `10 KB`, `1,024 KB`, as with nothing loaded |
| Where files sort | **not run** | The fixture root contains no files |
| Properties dialog | **pass** | `Large Properties`: Size 0 bytes, Size on disk 0 bytes, Contains 0 Files, 0 Folders |
| Copy engine | **pass** | `Files` copied to the Desktop and back to a new folder with `Folder.CopyHere` on the view's own folder object, so the copy ran inside Explorer. Names, lengths and SHA-256 identical in both copies. `in-copy=20` `_GetSize` calls were left untouched |
| Late value (`-Backend delayed -DelayMs 5000`) | **pass** | Cells blank 2.5 s after opening; values filled in one after another with no refresh from the test |
| No refresh feedback loop | **pass** | `refresh-sent=5` and `get-size calls=13` unchanged from 60 s to about 2 min after the last value, with the view open |
| Re-sort on late value | **does not happen** | A view sorted by Size descending kept its initial order while the values filled in. A manual re-sort is needed. Folder Size Lite's README reports the same for its own hook [S] |
| `-NoRefresh` | **pass** | 15 s after opening, with every value already cached and `refresh-sent=0`, the cells were still blank; they appeared after a manual refresh |

Hook duration with serving, in Explorer: `CFSFolder::_GetSize` 113 calls, mean 13 µs, maximum 59 µs, none at or above 100 µs. The `Prepare` and `Do` timings (0.6 ms and about 10 ms) include the original copy functions they wrap, not just the hook.

### Gate 3: activation and process scope (overlay route, `_GetSize` candidate, DLL `B9E05006…10D66023`)

| Check | Result | Evidence |
|---|---|---|
| Automatic load | **pass** | `register -Route overlay`, `restart-explorer`, no context menu opened. The adapter log was created within 1 s of the shell starting and ends its activation with `active`; `overlay-created=2`. The fixture then showed the mock values with no manual step |
| Hooks only in the real Explorer | **pass** | Activation logs exist only for `explorer.exe` process IDs |
| Process scope (elevated `status`) | **recorded** | With file dialogs open, three processes held the DLL: `explorer.exe` (`C:\WINDOWS\Explorer.EXE`), `Notepad.exe` (the packaged Notepad, File > Open) and `powershell.exe` (a Windows Forms `OpenFileDialog`). The two dialog hosts wrote no adapter log. In the `powershell.exe` dialog, showing `C:\FolderSizeSpike` with a Size column, every folder's Size cell was blank. The Notepad dialog could not be steered to the fixture by automation, so its cells were not read |
| Start-menu search | **not run** | Needs keyboard input, which the session could not deliver |
| Second application's dialog | **pass** (the `powershell.exe` host above) | |
| Explorer restart | **pass** | New process, new log ending in `active`, values shown |
| Crash-loop breaker | **pass** | Explorer ended with `taskkill /f` (not through the runbook) and started again by hand: the new log says `crash-loop breaker TRIPPED … Staying inert`, the DLL was mapped, the cells were blank |
| Rearm | **pass** | `rearm`, `restart-explorer`: `active`, values shown |
| Logoff and logon | **not run** | It would have ended the session that drives the runs |
| Second user | **not run** | No standard user accounts exist in the guest (maintainer, this session) |
| Disable | **pass** | `opt-out`, `restart-explorer`: DLL mapped, no new log, cells blank |
| Removal | **pass** | `unregister`, `restart-explorer`: elevated `status` shows no registration and no holder; `remove-files` deleted `C:\Program Files\FolderSizeSpike`; no `Approved` value left |

Observed in passing: on this build Windows did not restart the shell after `taskkill /f /im explorer.exe`, in any of three occurrences. Explorer had to be started again each time.

A view opened with `explorer.exe <path>` on the command line was hosted by a second process, `explorer.exe /factory,{75dff2b7-6936-4c06-a8bb-676a7b00b24b} -Embedding`, with the same image path. Views opened through `Shell.Application.Open` were hosted by the shell process. Whether the adapter activates and serves in the `/factory` process was **not run**.

### Gate 4: asynchronous mock backend (overlay route, `_GetSize` candidate, serving)

Each run: `opt-in -Candidate get-size -Serve -Backend …`, `restart-explorer`, open `C:\FolderSizeSpike\Many` (2,000 folders), then an automated loop of navigation between `Many` and its parent, sorting by Size and by name, and scrolling to random positions. Hook durations are measured inside Explorer by the adapter around the whole hook, original call included.

| Run | Driver | `_GetSize` calls | Mean | Maximum | under 10 µs | 10 to 100 µs | 100 µs to 1 ms | 1 to 10 ms | 10 ms or more | Outcome |
|---|---|---|---|---|---|---|---|---|---|---|
| hung | 143 actions in 60 s | 783,753 | 7 µs | 5,185 µs | 760,762 | 22,733 | 248 | 10 | 0 | Cells blank, `served=0`, `refresh-sent=0`. **pass** |
| disconnected | 143 actions in 60 s | 783,754 | 7 µs | 7,865 µs | 760,206 | 23,283 | 252 | 13 | 0 | Cells blank, `served=0`. **pass** |
| delayed, 2,000 ms | open, wait 30 s, one sort | 21,792 | 7 µs | 461 µs | 21,369 | 420 | 3 | 0 | 0 | Values arrived one per 2 s (14 of the visible rows after 30 s); sorting by Size put those rows in numeric order. **pass** |
| immediate | 475 actions in 45 s | 2,772,548 | 7 µs | 7,838 µs | 2,690,753 | 80,731 | 1,025 | 39 | 0 | All 2,000 values served; Size descending starts `D2000` (1,954 KB), `D1999`, `D1998` … and ends `D0001` (1 KB). **pass** |

- Explorer was never reported as not responding (sampled after each driver action), and the driver's own calls into Explorer took a median of 20 to 24 ms and at most 126 ms.
- No crash dump was written in the session (`C:\CrashDumps\explorer` is empty).
- With the hung and the disconnected backend the hook's duration distribution is the same as with a working backend, which is the evidence that it does not wait for the backend. The 62 calls between 1 ms and 8 ms across the runs are not explained; thread preemption is likely [A]. No call reached 10 ms.
- **Sorting cost.** One sort of 2,000 folders calls `_GetSize` tens of thousands of times: Explorer asks again for every comparison. The hook builds the item's path on each call (about 7 µs). A product needs a cheaper key than a freshly built path string.
- **Repeated refresh.** In the immediate run `refresh-sent` went from 2,000 to 4,005 during rapid navigation, so paths were fetched and notified a second time, presumably after leaving the bounded cache [A]. It is not a tight loop (see gate 2), but it is one notification per re-fetched folder.
- **Not logged.** The resolver's queue-full and busy counts are not in the adapter log, so the runbook's "queue-full and busy counts" were not recorded.
- Ascending Size order in `Many` was not captured: the test's ascending request did not change the direction in that run.

### State after the session

Nothing is registered, no process holds the DLL, the opt-in file is absent, `C:\Program Files\FolderSizeSpike` is removed, Explorer has no module from outside `C:\Windows`, a folder opens, files sort by Size, and a file copy through Explorer produced an identical file. User Account Control is still set to "never notify".

### Follow-up run: refusing the load outside Explorer (overlay route)

Asked for by the maintainer after gate 3 showed the DLL mapped into other programs. Release DLL SHA-256 `4437C31D7882B82D177946B69C8B2F4A45B36576F674013601E8EDD0642BF805`: `DllMain` returns `FALSE` on process attach unless the process image is `%WINDIR%\explorer.exe`, so the loader unmaps the DLL at once. Same guest and module identity as above; `_GetSize` candidate, serving.

- Explorer: activation at shell start (`active`), mock values shown. **pass**
- With a file dialog open in the packaged Notepad and one in `powershell.exe` (Windows Forms `OpenFileDialog` at `C:\FolderSizeSpike`), an elevated `status` listed **only `explorer.exe`** as holding the DLL. Both dialogs listed their items normally (8 fixture folders in the `powershell.exe` dialog). **pass**
- No application error (event 1000) was logged during the run and no crash dump was written. The only Application-log entries were two Winlogon 1002 events ("The shell stopped unexpectedly"), at the times of the runbook's own two Explorer restarts.
- Not measured: whether those programs attempt the load again on every dialog or every item, and what each failed attempt costs them. The DLL is still read and mapped for an instant on each attempt.
- Afterwards: unregistered, Explorer restarted, no holder, installed files removed.

### Safety checks added to the build (no Explorer involved)

- **Load-refusal test** (`core-tests/test_adapter_load_refusal.cpp`, test `AdapterRefusesToLoadOutsideExplorer`). The test process loads the built adapter DLL with `LoadLibraryExW` and expects the load to fail with `ERROR_DLL_INIT_FAILED` and the DLL not to remain mapped. It fails, not skips, if the DLL is missing. Only the refusal path runs: C runtime start-up, `DllMain`'s image check, unload.
- **Import check** (`spike.ps1 import-check`, run by `spike.ps1 all` after both builds). Uses `dumpbin /imports`. The DLL may import only from `SHELL32`, `ole32`, `KERNEL32`, `bcrypt` and `ADVAPI32`, and none of a list of cross-process and global-hook functions (`WriteProcessMemory`, `ReadProcessMemory`, `VirtualAllocEx`, `CreateRemoteThread`, `QueueUserAPC`, `SetWindowsHookEx`, `SetWinEventHook`, `DuplicateHandle`, `CreateProcess*` and others). It also checks the adapter sources: every `OpenProcess` asks only for `PROCESS_QUERY_LIMITED_INFORMATION`, and `OpenThread` is used only behind the same-process filter.
  - `VirtualProtectEx` and `VirtualQueryEx` are imported. They come from Detours' `DetourVirtualProtectSameExecuteEx`, which Detours calls with `GetCurrentProcess()` only. Detours' `creatwth.cpp` and `uimports.cpp`, which write into other processes, are not compiled. [I, read at the pinned commit]
- **Both checks were shown to fail on a deliberately broken build** (`DllMain` refusal removed and a `WriteProcessMemory` reference added): the import check reported `imports forbidden function WriteProcessMemory` and the test failed at `module == nullptr`. [M]
- **Incremental-build hazard found while doing that.** After the source was restored, an incremental Release build did not relink the DLL, and the import check kept failing on the stale binary. Deleting `out\obj\x64\Release\adapter` and `out\x64\Release\adapter` and rebuilding fixed it. A DLL that is registered in the VM, and any release binary, should come from a clean build. [M]

## Option 3: an Explorer-only load point (desk research, nothing registered)

Question: is there a registration that only the shell process reads, so that no other program ever loads the DLL, even briefly?

- **`SHLoadInProc`**, the documented API that loaded an object into the shell process, "has been disabled and returns E_NOTIMPL" from Windows Vista on [D] ([SHLoadInProc](https://learn.microsoft.com/windows/win32/api/shlobj_core/nf-shlobj_core-shloadinproc)).
- **`ShellServiceObjectDelayLoad`** (`HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\ShellServiceObjectDelayLoad`). No current Microsoft documentation found. In the guest [M]: the key exists with one value, `WebCheck`, pointing at `{E6FB5E20-DE35-11CF-9C87-00AA005127ED}`, a CLSID that is **not registered**; `webcheck.dll` is not loaded in Explorer. It looks vestigial; whether Explorer still reads it is unknown [P].
- **`ShellServiceObjects`** (`HKLM\…\CurrentVersion\ShellServiceObjects`) and **`Explorer\SharedTaskScheduler`**: neither key exists in the guest [M]. No current documentation found.
- These keys are listed in published autostart-persistence research [I] ([Hexacorn, "Beyond good ol' Run key"](https://www.hexacorn.com/blog/category/autostart-persistence/page/4/)). Security tools that enumerate autostart locations are likely to flag an entry there [A].

Assessment: no documented Explorer-only load point was found. The undocumented ones are either disabled or of unknown status, and using one would look like malware persistence. Testing whether Explorer still honours `ShellServiceObjectDelayLoad` would need a registration and an Explorer restart in the VM; not done.
