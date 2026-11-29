# Explorer spike: build and virtual-machine runbook

Phase 0A prototype. **Mock data only.** It answers one question: can a folder's size appear as a native, numeric, sortable value in File Explorer's Size column, and through which mechanism?

> **Virtual machine only.** Nothing in this folder is registered, loaded into Explorer or run elevated on a physical machine. `vm.ps1` refuses to run outside a Hyper-V guest. Take a checkpoint before the first load, and revert to it afterwards.

## What is here

| Path | What it is | Runs on |
|---|---|---|
| `core/` | Static library: bounded cache, request queue, worker, mock backend, module-identity checks, activation guards | Built and unit-tested anywhere |
| `core-tests/` | Unit tests for `core` | Anywhere, non-elevated |
| `adapter/` | `foldersize-spike.dll`: three registered shell objects plus the candidate hooks | Built anywhere; **loaded only in the VM** |
| `third_party/detours-lib.vcxproj` | Microsoft Detours v4.0.1 (MIT), fetched by `spike.ps1 fetch-deps` | Linked into the adapter |
| `spike.ps1` | Build, test, format, lint. Never registers or loads anything | Anywhere |
| `vm.ps1` | Runbook commands: fixture, opt-in, register, unregister, status, logs | VM only |
| `way-out.cmd` | Emergency removal that needs only `cmd.exe` and `reg.exe` | VM only |

## How the adapter behaves

The DLL contains three COM classes. Each run registers **one** of them (`vm.ps1 register -Route …`):

| Route | Registry location (HKLM) | Purpose |
|---|---|---|
| `property-handler` | `SOFTWARE\Classes\Directory\ShellEx\PropertyHandler` | Supported-route test (ADR-002 alternative 2b). Claims only `System.Size` |
| `context-menu` | `SOFTWARE\Classes\Directory\shellex\ContextMenuHandlers\FolderSizeSpike` | Manual load: right-clicking a folder loads the DLL. Adds no menu items |
| `overlay` | `SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers\FolderSizeSpike` | Automatic load at Explorer start. Never claims an item, so no overlay is drawn |

Each also writes `SOFTWARE\Classes\CLSID\{…}` and a value under `Shell Extensions\Approved`. `vm.ps1 unregister` and `way-out.cmd` remove exactly these keys.

What happens when the DLL is loaded:

1. `DllMain` records the module handle and nothing else.
2. In any process other than `%WINDIR%\explorer.exe`, `DllGetClassObject` returns `CLASS_E_CLASSNOTAVAILABLE` and the DLL does nothing. Gate 3 records which processes map it anyway.
3. In Explorer, the first `DllGetClassObject` starts one activation thread. That thread stays inert unless all of these pass, in order:
   - the machine is a Hyper-V guest (a spike-only safety catch);
   - `%LOCALAPPDATA%\FolderSizeSpike\opt-in.txt` exists and parses;
   - the crash-loop breaker allows activation (see below);
   - `windows.storage.dll` matches the compiled-in allow-list on version, SHA-256, PE timestamp and SizeOfImage;
   - every RVA the selected candidate needs lies in an executable section.
4. If every guard passes, the activation thread:
   - pins the DLL, which never unloads until Explorer exits;
   - installs the selected candidate's hooks in one Detours transaction;
   - starts the mock backend's worker and the log reporter.

**Hooks.** Every hook calls the original first. It may replace only a successful blank result (`VT_EMPTY`; at the property store also `VT_NULL`, which is what it returns for folders), and only when all of these hold:
- the path is under `C:\FolderSizeSpike\`;
- `serve=on` is set;
- the object's vftable pointer equals the allow-listed value.

On a cache miss the hook returns the original blank and queues the request. It never waits.

**Allow-list.** The compiled-in list holds exactly one identity: the VM's `windows.storage.dll` 10.0.26100.9444, SHA-256 `CF4793B9…FB55703`. The development host's identity is deliberately absent.

**Crash-loop breaker.** On activation the adapter writes `%LOCALAPPDATA%\FolderSizeSpike\armed.txt`. `vm.ps1 restart-explorer` and `vm.ps1 rearm` delete it.

If activation finds the file and the Explorer process it names is gone, the previous Explorer ended without the runbook: a crash, or an unprepared logoff. The adapter then stays inert until `vm.ps1 rearm`. Run `rearm` before any planned logoff or restart.

**Evidence.** Everything goes to `%LOCALAPPDATA%\FolderSizeSpike\adapter-<pid>.log`:
- the activation steps and the module identity;
- up to 512 observations, recording the vftable RVA, HRESULT, VARTYPE and fixture path;
- every 10 seconds: counters, plus per-hook timing (mean, maximum and a histogram of call durations).

Paths outside the fixture are counted, never logged.

**Opt-in file.** `vm.ps1 opt-in` writes it:

| Option | Values | Default |
|---|---|---|
| `-Candidate` | `none` (load and log only), `property-store`, `get-size` | `none` |
| `-Serve` | present: replace blanks with mock values; absent: observe only | absent |
| `-Backend` | `immediate`, `delayed`, `hung`, `disconnected` | `immediate` |
| `-DelayMs` | milliseconds for `delayed` | 500 |
| `-NoRefresh` | present: do not send `SHChangeNotify(SHCNE_UPDATEITEM)` after a value arrives | absent |

**Mock fixture** (`vm.ps1 fixture` creates the folders; the sizes are compiled in):

| Folder under `C:\FolderSizeSpike` | Mock size |
|---|---|
| `Small` | 1,234 bytes |
| `Medium` | 5 MiB |
| `Large` | 3 GiB |
| `Huge` | 2 TiB (larger than 32 bits) |
| `Zero` | 0 bytes (a real zero) |
| `Unlisted` | none: must stay blank |
| `Many\D0001` … `Many\D2000` | n × 1,000 bytes |
| `Files\*.bin` | real files of 0 B, 1 KiB, 10 KiB, 1 MiB; their sizes must not change |

## Build

Run from the repository root in PowerShell 7, non-elevated:

```powershell
pwsh -NoProfile -File tests\explorer-spike\spike.ps1 all
```

This fetches Detours, checks formatting, builds Debug and Release, runs the unit tests in both, and runs clang-tidy. Output goes to `out\x64\<Configuration>\`. `vm.ps1 register` uses the **Release** DLL unless given `-Configuration Debug`.

## Command reference

Every command is one line, run from the repository root. Commands marked **E** need an elevated PowerShell 7 (Run as administrator). The others must run **non-elevated**: an Explorer started from an elevated prompt would run elevated.

```text
pwsh -File tests\explorer-spike\vm.ps1 status                 status (run elevated for the complete process list)
pwsh -File tests\explorer-spike\vm.ps1 fixture                create C:\FolderSizeSpike
pwsh -File tests\explorer-spike\vm.ps1 opt-in -Candidate none -Serve
pwsh -File tests\explorer-spike\vm.ps1 opt-out
pwsh -File tests\explorer-spike\vm.ps1 rearm
pwsh -File tests\explorer-spike\vm.ps1 restart-explorer
pwsh -File tests\explorer-spike\vm.ps1 log
pwsh -File tests\explorer-spike\vm.ps1 register -Route context-menu        (E)
pwsh -File tests\explorer-spike\vm.ps1 unregister                          (E)
pwsh -File tests\explorer-spike\vm.ps1 remove-files                        (E)
pwsh -File tests\explorer-spike\vm.ps1 crash-dumps                         (E)
```

## Way out

Use these in order. Each one works without Explorer.

1. **Inert, no elevation.** Ctrl+Shift+Esc opens Task Manager → *Run new task* → `"C:\Program Files\FolderSizeSpike\way-out.cmd"`. Leave the administrator box unticked. This deletes the opt-in file and restarts Explorer. After the restart the adapter loads but does nothing.
2. **Remove the registration.** Same as step 1, but **tick** "Create this task with administrative privileges". This also deletes every spike registry key. Explorer is not started elevated, and on 10.0.26100.9444 it did **not** come back by itself: use *Run new task* → `explorer.exe` with the box **unticked**.
3. **Revert** the virtual machine to its checkpoint from Hyper-V Manager on the host.

The script is copied to `C:\Program Files\FolderSizeSpike\` by `register`. Before that, it is at `tests\explorer-spike\way-out.cmd` in the repository.

## Before the first load (maintainer)

1. Crash dumps for Explorer: `vm.ps1 crash-dumps` (**E**). This writes full dumps to `C:\CrashDumps\explorer`.
2. Pause Windows Update: Settings → Windows Update → *Pause updates*. The module identity must not change during the spike.
3. Standard user accounts, if gate 3's multi-user check is wanted in this session: Settings → Accounts → Other users → *Add account*.
4. Take a checkpoint in Hyper-V Manager on the host and confirm it to the session. **Nothing is loaded before this.**

## Runs

Change one thing per run. Each run follows the same sequence:
1. Configure the run.
2. `restart-explorer`.
3. Act.
4. Collect `status` (elevated) and `log`.
5. Record the result in `docs/research/explorer-spike-notes.md`.

**If Explorer crashes or hangs, stop.** Use the way out, keep the dump and the log, record the run as failed, and do not retry the same build.

### R0 Baseline (nothing loaded)

1. `vm.ps1 fixture`.
2. Open `C:\FolderSizeSpike` in Details view. Record the Size column: folders are expected to be blank. Sort by Size, then record the order.
3. Open `C:\FolderSizeSpike\Files` and record the file sizes.
4. Check the way out with nothing registered: run `tests\explorer-spike\way-out.cmd` from Task Manager's *Run new task*. Explorer must come back. `status` must show no holder.

### Gate 1, in the order §8 requires

Results of the runs on 10.0.26100.9444 are in `docs/research/explorer-spike-notes.md`: R1 failed, R3 served but did not sort, R5 served and sorted. R4 and R5 are therefore also run when R3 fails gate 2, not only when it fails gate 1. The manual load must be on a **folder**; a file's context menu does not load the adapter.

| Run | Configure | Act | Pass means |
|---|---|---|---|
| R1 supported route (2b) | `register -Route property-handler` (E); `opt-in -Candidate none -Serve` | Open `C:\FolderSizeSpike` in Details; wait 10 s; press F5 | The Size cells of `Small`…`Zero` show mock values and `Unlisted` stays blank. The log shows `handler size-requests` > 0 |
| R2 property store, observe | `unregister` (E), `restart-explorer`, `register -Route context-menu` (E); `opt-in -Candidate property-store` | Right-click any folder (manual load); open the fixture in Details; F5 | The log has `store-size` observations for fixture folders, with their `vftable` and `vt` |
| R3 property store, serve | Only if R2 showed blank (`vt=0` or `vt=1`) store calls for fixture folders with `vftable=0x006A24C8`: `opt-in -Candidate property-store -Serve` | As R2 | As R1 |
| R4 `_GetSize`, observe | Only if R1 and R3 fail: `opt-in -Candidate get-size` | As R2 | The log has `get-size-blank` observations. **Stop after R4.** The observed `vftable` RVA must be matched to a `CFSFolder` vftable symbol from the public PDB, and the source changed, before R5 |
| R5 `_GetSize`, serve | After the reviewed change to `cfsFolderObjectVftable` in `adapter/allow_list.cpp`, a rebuild, `unregister`, `restart-explorer`, `register -Route context-menu`; then `opt-in -Candidate get-size -Serve` | As R2 | As R1 |

### Gate 2, on the candidate that served

- **Sorting.** Sort by Size ascending, then descending. Expected order: `Zero` < `Small` < `Medium` < `Large` < `Huge`. Record where `Unlisted` (blank) and the files sort.
- **Files unchanged.** `Files\*.bin` must show the same sizes as in R0.
- **Copy engine.** Copy `C:\FolderSizeSpike\Files` to the Desktop and back. The copy must succeed and the copied files must be identical. The log must show `in-copy` counts if the copy path reached `_GetSize`.
- **Properties.** The Properties dialog of `Large` must still show the real size (0 bytes).
- **Late value.** Set `opt-in … -Serve -Backend delayed -DelayMs 5000`, then `restart-explorer` and open the fixture. The cells are blank first and then fill in without F5. Over the next 60 seconds `refresh-sent` must not grow while the view stays open; that would be a feedback loop. Record whether a view sorted by Size re-sorts by itself.
- **No refresh.** Repeat with `-NoRefresh`. The values must appear only after F5.

### Gate 3, activation and process scope

- **Automatic load.** `unregister` (E), `restart-explorer`, `register -Route overlay` (E), `opt-in` with the serving configuration, `restart-explorer`. Do **not** right-click anything. Values must appear when the fixture is opened. The log must show activation at Explorer start.
- **Process scope.** With the overlay route active, do all three, then run `status` **elevated** and record every process that holds `foldersize-spike.dll`, with its path:
  - open Notepad → File → Open, browse to `C:\FolderSizeSpike` and switch to Details;
  - do the same in a second application if one is installed;
  - start a search from the Start menu.
  
  Outside Explorer the sizes must stay blank.
- **Explorer restart.** `restart-explorer`; the adapter activates again.
- **Breaker.** End Explorer from Task Manager, not through `vm.ps1`. Windows restarts the shell. The new log must say `crash-loop breaker TRIPPED` and the values must be blank. Then `rearm` and `restart-explorer`.
- **Logoff.** `rearm`, sign out and sign back in. The adapter activates and the values appear.
- **Disable.** `opt-out`, then `restart-explorer`. The values stay blank, and the new log has no `activation` line.
- **Removal.** `unregister` (E), `restart-explorer`, `status` (E): no process holds the DLL. Then `remove-files` (E).

### Gate 4, asynchronous mock backend

Use the serving candidate and the overlay route. For each run, change only `-Backend`, then `restart-explorer`.

| Run | `-Backend` | Act | Record |
|---|---|---|---|
| R-hung | `hung` | Open `Many`, scroll, sort by Size, go back and forth to the parent for 60 s | Explorer stays responsive; values blank; `timing` lines (mean, maximum, histogram) |
| R-disconnected | `disconnected` | As above | Values blank; `timing` lines |
| R-delayed | `delayed -DelayMs 2000` | Open `Many`; wait; sort by Size | Values arrive; the sort order matches D0001…D2000; queue and timing counters |
| R-immediate | `immediate` | Open `Many`; rapid navigation | `timing` lines; queue-full and busy counts |

The evidence that hooks never wait is the `timing` lines: the maximum and the histogram of hook durations measured inside Explorer.

## After the session

1. `unregister` (E), then `restart-explorer`. `status` (E) must show no process holding the DLL. Then `remove-files` (E).
2. Check normal behaviour: open a folder, sort by Size, copy a file.
3. Record every run in `docs/research/explorer-spike-notes.md`: the DLL's SHA-256 and configuration, the module identity, the route, the steps and the outcome (pass, fail or not run).
4. Revert the virtual machine to its checkpoint.
