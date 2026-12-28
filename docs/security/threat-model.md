# Threat model: service, pipe and Explorer adapter

**Status:** Draft, 2026-12-27. Section 8 is decided. The service and pipe controls are partly built and tested in GitHub Actions, on test volumes only; the rest are not built.  
**Covers:** version 1 as specified in `SPEC.md`. The service program and command-line tool exist for test volumes; the installer, map helper and product adapter do not.  
**Labels:** [M] measured by the project, [D] documented by Microsoft, [A] assumption or reasoning, to be tested.

Controls are marked **Built**, **Planned** (required, not written) or **Open** (not decided).

## 1. What is protected

| Asset | Why it matters |
|---|---|
| Names of all files and folders on a volume | The index holds every one, including those in other users' profiles |
| Folder totals | A total counts files the person asking may not be able to list |
| The service's rights | It can read a raw volume, so whoever controls it can read every file on it |
| Explorer | The adapter runs inside it for every user. A fault there can take away the desktop |
| Correct totals | A wrong size shown as exact misleads people about what to delete |
| The computer's disk, memory and processor time | The service runs all the time and on behalf of all users |

## 2. Who might attack

| Actor | Can do | In scope |
|---|---|---|
| Another signed-in user | Run any program, create any files in their own folders, talk to the pipe | **Yes, the main one** |
| Malware running as a user, not elevated | The same, plus change that user's own Explorer | Yes |
| A compromised low-privilege service | The same, and it may hold the impersonation privilege | Yes |
| Someone on the network | Reach named pipes over file sharing if they are not closed to it | Yes |
| Someone who controls the map download or the project's hosting | Serve a crafted compatibility map | Yes (ADR-002) |
| Someone who prepared an NTFS disk | Present malformed or extreme metadata | Yes, for parsing |
| An elevated administrator, SYSTEM or a kernel driver | Everything | No. They can already read every file and replace the service |
| Someone with the disk in another computer | Read the index like any other file | No. That is what disk encryption is for |

An administrator's programs that are **not** elevated count as ordinary programs for changing anything. For reading totals see decision 1. Microsoft does not treat same-desktop elevation as a security boundary ([UAC](https://learn.microsoft.com/en-us/troubleshoot/windows-server/windows-security/disable-user-account-control)) [D].

## 3. Boundaries

```mermaid
flowchart LR
    subgraph U[Each user, untrusted]
        E[Explorer + adapter]
        C[Command line]
        X[Any other program]
    end
    subgraph S[Service, privileged]
        P[Pipe and authorization]
        I[Indexer]
    end
    N[(NTFS volumes)] -->|B2: metadata| I
    I --> D[(Protected index)]
    D --> P
    E <-->|B1: pipe| P
    C <-->|B1: pipe| P
    X <-->|B1: pipe| P
    H[Map helper, low privilege] -->|B3: signed maps| E
    W[Project hosting] --> H
    A[Installer and settings, elevated] -->|B4| S
```

**The service cannot tell programs apart.** The adapter runs inside a process the user controls, so any program the user runs can ask what the adapter can ask. Access is decided per user, never per program.

## 4. B1: the pipe

| ID | Threat | Control | State |
|---|---|---|---|
| P1 | A user asks about a folder they may not list | The service opens the folder as the caller, with list access, and looks up the file ID from that handle (ADR-008). If impersonation fails, the request is refused | Built [M] |
| P2 | A total reveals the size of files the caller may not list | The administrator's setting, off by default; administrators always see totals (decision 1). When on, this is an accepted risk: section 7, R1 | Built, with a provisional registry value and a command that explains it before turning it on [M]; no installer yet |
| P3 | The answer reveals whether a hidden folder exists | One answer for "not allowed", "does not exist" and "not indexed". A caller can learn the difference by opening the folder directly; the service must not add to it | Built [M] |
| P4 | A path is swapped between the check and the lookup | One open, and only its handle is used afterwards. No second lookup by name | Built; tested while a folder is swapped for a junction and back [M] |
| P5 | A path is redirected: network path, device path, substituted drive, junction | Accept only absolute paths on a fixed drive. Drive letters resolve in the caller's own session while impersonating [A], so the handle's volume GUID must match an indexed volume. Open the folder itself, not a junction's target | Built, drive-letter paths only; tested with redirected drive letters, to folders and to a network share [M] |
| P6 | Another process takes the pipe name first and poses as the service | The service creates the first instance exclusively ([CreateNamedPipe](https://learn.microsoft.com/en-us/windows/win32/api/namedpipeapi/nf-namedpipeapi-createnamedpipew)) [D] and reports a failure if it cannot. The adapter checks that the pipe's owner is SYSTEM or Administrators **before it writes anything** | Built [M] |
| P7 | A false server uses the caller's identity | P1 needs clients to allow impersonation, so a false server that holds the impersonation privilege could act as the user. A server impersonates the sender of the last message it read ([ImpersonateNamedPipeClient](https://learn.microsoft.com/en-us/windows/win32/api/namedpipeapi/nf-namedpipeapi-impersonatenamedpipeclient)) [D], so a client that checks the owner first gives it nothing to use [A]. This also applies to the command line, above all when elevated | Built in the C# client [M]; the adapter needs its own |
| P8 | Access from the network | Remote clients rejected when the pipe is created, and the network group denied in its access list | Built; tested with a network sign-in on the same computer [M], not from another one |
| P9 | Default pipe permissions | The default lets Everyone and the anonymous account read [D]. Set an explicit list: SYSTEM and Administrators full, signed-in users read and write but not "create instance" | Built; an anonymous caller and a program in an app container are refused by the pipe itself [M] |
| P10 | Malformed or oversized messages | Fixed limits on message and batch size, checked before any allocation; version checked first; a bad message closes the connection. Fuzz tests | Built, with random-damage tests [M] |
| P11 | One user exhausts the service: many connections, huge batches, never reading, or folders that are slow to open | Limits per user (not per connection) on connections, waiting requests and folder opens in progress; time limits with cancellation. Instances of one pipe cost kernel memory [D] | Built: limits on connections and folder lookups, time limits, and a stuck open is cancelled. Tested with a folder held by an ordinary user, with an open that cannot be cancelled, and with an ordinary user in another Windows session taking every connection they can get while a second ordinary user and an administrator are served [M]. Connections that wait for changes have a separate limit per user, and one user holding all of theirs does not affect another [M]. Programs of different users in one Windows session (for example "Run as different user") share that session's 8 connections, so there one user can hold up another |
| P12 | An ordinary user runs an administrator command | Rebuild requires Administrators **enabled** in the caller's token, checked per request. The setting is not changed through the service at all: the tool writes it to a part of the registry only administrators can change. No command creates or resizes a journal | Rebuild is built: refused to an ordinary user, to an unelevated administrator, and on a connection an ordinary user opened [M]. The setting is refused by Windows to an ordinary user and an unelevated administrator [M] |
| P13 | Status reveals activity or volume contents | Ordinary users get only: indexed or not, building, up to date, unavailable. Object counts, errors and progress are for administrators | Built: each volume's drive letter and state, and whether the caller gets sizes. Only administrators, elevated or not, learn why a volume is unavailable [M]. No counts or progress yet |
| P14 | Change notifications reveal what others do | Send only "something on this volume changed", at a limited rate, never a path or ID. Free disk space already reveals about as much [A] | Built ([ADR-012](../adr/ADR-012-change-notifications.md)): a drive letter and nothing else, at most every 10 seconds per drive whoever asks, and only to those who get sizes [M]. It also tells them that a folder was created somewhere on the drive. No client uses it yet |
| P15 | Stale answers after access is removed or the setting is turned off | The service stores no authorization results; every request is checked again. The adapter's entries expire quickly, and a setting change clears them. Sizes already on screen cannot be taken back | Built in the service [M]: turning the setting off also ends waits for changes, within 10 seconds. There is no adapter cache yet |
| P16 | A malformed reply harms Explorer | The adapter's parser is C++: same bounds checks and malformed-input tests as `core/module_identity.cpp` (ADR-007) | Planned |

## 5. B2: volume contents, and the index

| ID | Threat | Control | State |
|---|---|---|---|
| V1 | Malformed layout or journal records | Bounds checks and unit tests on malformed buffers; unknown journal record versions rejected (ADR-001, ADR-005) | Built |
| V2 | Sparse files and hard links push a total past 64 bits | Exact 128-bit sums; too large reads as unknown (ADR-004) | Built |
| V3 | A user makes one file unreadable to block updates | The failing batch is split until the file is alone (ADR-005) | Built; not run against a real journal |
| V4 | A user creates millions of files or constant changes | Bounded batches. Indexing stops, and no sizes are shown, while the drive that holds the index has less than 1 GB or 5% free, whichever is smaller (maintainer, 2026-12-28). A failed build leaves nothing behind | Built, also for a disk that is really full [M]. Limits on database size and on how often the index is rebuilt are open |
| V5 | A user makes other people's totals read as unknown | One such file marks every folder above it. Shown as unknown, never as a wrong size | Accepted: R3 |
| V6 | The index folder is read, planted or redirected | Created for SYSTEM and Administrators only; an unsafe existing folder is refused (ADR-004) | Built; closed to a second real user, and used by the restricted service [M] |
| V7 | Names in logs, or names that forge log lines or terminal output | No names in the service log. The command line escapes control and text-direction characters | Built: the service log holds no names, and the command line prints such characters as codes [M] |
| V8 | Names stay in the database after a file is deleted | Free database pages can still hold them [A]. Only administrators can read it. Uninstall offers to remove it | Accepted: R4 |
| V9 | A volume that is easier to read than usual | On attached VHDX volumes, an unelevated process could list every name [M]. Windows allows that; the service adds nothing. Version 1 indexes fixed volumes only, and some external drives present themselves as fixed [A] | Open: which to index |

## 6. B3 and B4: maps, installation and the service itself

| ID | Threat | Control | State |
|---|---|---|---|
| M1 | A crafted or replayed map corrupts Explorer | Offline root key; short-lived signing key; untested maps off by default. Module hash, version and expiry inside the signature are proposed (ADR-002) | Planned |
| M2 | A user replaces a map that other users' Explorers load | Installed maps sit where ordinary users cannot write. The adapter verifies the signature itself, whoever wrote the file | Planned |
| M3 | The download helper is compromised | Low privilege, no access to the index, and no pipe rights beyond an ordinary user's. The service never parses downloads | Planned |
| S1 | Program files or settings are changed by a user | Protected install folder; settings writable by administrators only; libraries loaded only from the install folder | Partly built: an ordinary user cannot change the setting [M]. The install folder is planned; the service can already keep its index with only the rights an installer would give it [M] |
| S2 | A silent or repeated install turns the setting on | An unattended install leaves it off unless it is named explicitly. An upgrade keeps the current value | Planned |
| S3 | A bug in the service gives an attacker its rights | Managed code, a small protocol, and a reduced identity: decision 3 | Built; tested on Windows Server 2025 [M], not on Windows 11 |
| S4 | A faulty adapter crash-loops Explorer | The spike's crash breaker, with a count that survives restarts (ADR-002) | Planned |

### Findings that change earlier records

1. **Backup privilege is not needed for indexing.** Confirmed 2026-12-27: the service built and followed an index, including a folder only administrators may open, with impersonation as its only declared privilege [M]. What was known before: The layout query worked as LocalSystem without it [M], and the P1 folder open runs as the caller. Only reparse-tag lookups and the fallback directory provider use it [M]. Leaving it out removes the right to read any file by name. It does not remove raw volume access.
2. **A restricted service SID conflicts with the protected index folder.** With that SID type, writes must also be allowed for the service SID or a few general ones ([SERVICE_SID_INFO](https://learn.microsoft.com/en-us/windows/win32/api/winsvc/ns-winsvc-service_sid_info)) [D]. `ProtectedDirectory` grants only SYSTEM and Administrators, and refuses a folder that grants anyone else. The service could then not write its own index [A]. The class can now accept one service SID, tested without a real restricted service [M]. The pipe grants it as well, for the same reason.

## 7. Risks that remain

| ID | Risk | Why it is accepted |
|---|---|---|
| R1 | **With the setting on, users can work out sizes they may not see.** `C:\Users` is normally listable, and its total includes every profile. On a computer with two users, each can subtract their own folder, get the other's size to the byte, and watch it change. An exact size can also hint at which known files are present | Accepted with the simple policy of 2026-11-28, so the administrator must be told plainly. Per-user filtering is the real fix and is deferred. Rounding would only blur it |
| R2 | Reducing the service's identity does not contain a full compromise | Raw volume access reads everything. The reduction limits accidents and some attacks |
| R3 | A user can make shared folders' totals read as unknown | It wastes a feature and reveals nothing |
| R4 | Deleted names may remain in the protected database | Administrators only |
| R5 | A user's own malware can read the totals that user can | It can already list the same folders |

## 8. Decisions taken by the maintainer, 2026-12-27

**1. While the setting is off, administrators still see totals**, elevated or not. Explorer normally runs without elevation even for administrators, so requiring elevation would leave it blank for everyone.

- The service looks for the Administrators group in the caller's token, including when Windows has marked it deny-only, and refuses sandboxed and low-integrity callers.
- Cost, accepted: an administrator's unelevated programs can learn sizes.
- Rejected: elevated programs only; nobody.

**2. The installer says:**

> **Show folder sizes to everyone who uses this computer**
>
> ☐ Let everyone who signs in to this computer see folder sizes in File Explorer
>
> A folder's size includes files the person isn't allowed to open. For example, someone could work out how much another user stores on this computer, and see when it changes. They can't see file names or open the files.
>
> If this is off, only administrators see folder sizes. You can change this later.

**3. The service runs as LocalSystem with a reduced identity:** all but the needed privileges removed (impersonation stays; backup only if a test shows a need) and a restricted service SID. Windows removes undeclared privileges at start ([required privileges](https://learn.microsoft.com/en-us/windows/win32/api/winsvc/ns-winsvc-service_required_privileges_infow)) [D].

- Rejected: a dedicated account in Administrators, which has administrator rights anyway [A].
- Deferred: two processes, with a low-privilege one answering the pipe. Better isolation, but a second protocol to secure. Reconsider if the pipe grows beyond a few commands.

**4. With the setting on, everyone signed in to a desktop sees totals, including through Remote Desktop.** The test is the Interactive group in the caller's token, which Remote Desktop sign-ins also carry ([security identifiers](https://learn.microsoft.com/en-us/windows-server/identity/ad-ds/manage/understand-security-identifiers)) [D]. It leaves out file sharing, services and scheduled tasks that run while the user is signed out [A].

## 9. Tests that must pass before real totals are served

Each runs on Windows with two real ordinary users and one administrator. A failure blocks release.

| Test | Covers |
|---|---|
| Folder the caller may not list, missing folder and unindexed folder give the same answer | P1, P3 |
| Setting off: each kind of caller gets exactly what decision 1 says; turning it off takes effect on the next request | P2, P15 |
| Removing a user's access to a folder takes effect on the next request | P15 |
| Folder swapped for a junction during requests; network, device and substituted-drive paths | P4, P5 |
| Pipe name taken before the service starts: service reports it, clients send nothing | P6, P7 |
| Connection from another computer, and from an anonymous, low-integrity and sandboxed process | P8, P9 |
| Fuzzed requests and fuzzed replies | P10, P16 |
| One user holds every connection, never reads, or asks for slow folders while another user is served | P11 |
| Administrator commands from an ordinary user and an unelevated administrator | P12 |
| Status and notifications seen by an ordinary user contain no name, path, ID or count | P13, P14 |
| Service runs with the reduced identity: build, journal, folder check, database writes | S3, both findings |
| Disk full during a build and during an update | V4 |
| Tampered, expired and mismatched maps; map folder not writable by users | M1, M2 |
| Logs after a run over hostile names contain none of them | V7 |

## 10. When to revisit

Any new pipe command, a new kind of client, indexing other volume types, per-user filtering, or a change to how maps are delivered.
