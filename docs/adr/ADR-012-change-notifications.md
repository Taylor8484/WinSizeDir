# ADR-012: Change notifications

**Status:** Option B chosen by the maintainer (2026-12-28) and built in the service; the numbers are provisional, and nothing uses it yet  
**Last updated:** 2026-12-28  
**Specification:** docs/spec/ipc.md (§9), docs/spec/explorer-integration.md (§8), docs/spec/security.md

Claims are marked as in the other records: [D] documented, [M] measured in this project, [A] assumed, [P] still to be tested.

## The question

The service knows a folder's new size about half a second after a file is closed (median 0.3 s, at most 0.6 s in the test VM; ADR-005) [M]. How does File Explorer find out, so that a size on screen does not stay wrong, and what does that tell a user about other people's activity?

## What is known

- **Explorer can show a late value.** `SHChangeNotify(SHCNE_UPDATEITEM)` for a folder made its size appear without a manual refresh, and without a feedback loop. A view already sorted by size did not sort itself again (ADR-002) [M].
- **Asking is cheap.** In the flood test one program got about 10,800 answers in 8 seconds, connecting anew each time. That was one folder per request, with made-up totals, on a GitHub machine [M]. The cost with a real index and a screenful of folders is not measured [P].
- **A drive's activity is already visible.** Any program that may list one folder on a drive can read the drive's free space ([GetDiskFreeSpaceExW](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-getdiskfreespaceexw)) [D], and see it change.
- **Whoever gets sizes can already watch them.** They can ask for the size of `C:\` or `C:\Users` every second and see every change to the byte. This is the accepted risk R1 of the threat model.
- **The system drive is probably never quiet** [A]. Data drives often are.

## Requirements

- Never a path, a name, a file ID or a count (threat model, P13 and P14).
- Permission is checked again every time and never remembered (P15).
- No busy waiting: idle CPU stays near zero (SPEC §12).
- Limits per user, as for every other request (P11).
- Without notifications everything still works; sizes are only older.

## Options

| | A. Ask again on a timer | B. "Something on this drive changed" | C. "This folder changed" |
|---|---|---|---|
| **How** | Explorer asks again for the folders it showed, every few seconds | Explorer waits for a signal per drive, then asks again for the folders it showed | Explorer names the folders it shows, and the service says which of them changed |
| **Reveals** | Nothing new | That a size on the drive changed. Nothing new to someone who gets sizes and may list the drive, except new empty folders (below) | Nothing new, if access is checked again before each signal |
| **Work on a quiet drive** | Constant, for nothing | None | None |
| **Work on a busy drive** | Constant | The same as A, at the limited rate | Only for folders that really changed |
| **Service has to keep** | Nothing | One waiting request per program | A list of folders per program, compared with every update |
| **New code** | None in the service | One small operation | The most, and the hardest to secure: the list is remembered permission in all but name |

Not considered further:

- **Sending the changed path or the new size.** It would have to be checked against each user's rights at the moment of sending, and a mistake would leak directly.
- **Explorer watching the folders itself.** `ReadDirectoryChangesW` can watch a whole tree, but loses changes when its buffer overflows [D]. It would also put a watch on every folder shown inside Explorer.

## Decision: B

It is the simplest option that leaves a quiet computer alone, and it reveals next to nothing to a user who can already see sizes. C saves work only on busy drives, and can be added later if measurements show that matters: Explorer would still ask for sizes the same way.

The maintainer chose, on 2026-12-28:

- a signal per drive (B);
- the first change at once, then **at most one signal every 10 seconds per drive**;
- signals for **exactly those who get sizes**.

How it works:

1. A program that shows sizes asks the service, on a connection of its own, to wait for a change on one or more drives.
2. The first wait on a connection is answered at once with every indexed drive among them. The program then asks for all its sizes, so no change is lost before the first wait or after a reconnect.
3. Later waits are answered when a folder's size on one of the drives has changed, or when a drive starts or stops giving sizes. The answer holds drive letters and nothing else. A change between two waits is reported by the next one.
4. The program asks again for the folders it is showing, through the normal request with all its checks, and refreshes only those whose size is different.
5. Nothing changed for a minute: the service says so, and the program asks to wait again.

Details settled while building it:

- **The rate is one limit per drive for everybody**, not per connection. Otherwise a program could get around it by connecting again.
- **What counts as a change** is the sum of an update, because many updates take a size away and add it again. New content of the same size, a rename or a new date causes no signal.
- **A new folder does cause one**, even an empty one. Explorer may have asked for its size before the service knew it, and would otherwise keep showing none. So someone who gets sizes can learn that a folder was created somewhere on the drive, though not where, by whom or its name.
- **The setting** is read again at least every 10 seconds during a wait. Turned off, it ends the waits of those it affects as "not permitted".
- **A lost program** is noticed at once, because the service keeps reading its connection during the wait.

## Consequences

- **Connections.** Waiting takes a connection of its own, because the protocol answers one request at a time. Waiting connections have a limit of their own, 4 per user, on top of the 8 for questions. A fifth waiting program of one user is refused and shows older sizes.
- **A drive with constant changes** gives a constant signal, one per interval.
- **The sort order** of a view sorted by size still changes only when the user refreshes or sorts again.
- **Not settled here:** how the adapter knows which folders are still on screen. It only sees Explorer ask for sizes. That belongs to Phase 4 and matters the same for A, B and C.

## Evidence

`tests/service-unit` on a Windows runner in GitHub Actions, 2026-12-28 [M]:

- Two ordinary users with the setting off are refused. With it on they get signals that hold only the drive letter. Turned off during a wait, it ends the wait as refused, and a change after that does not reach them. An administrator's wait goes on.
- Changes every few milliseconds give one signal per interval. With the installed service and its 10 seconds, sizes were already right when the signal came.
- Changes that alter no size give no signal, on a real drive; in the storage tests, 600 random updates were compared with the totals before and after.
- One user holding every waiting connection stops neither another user's signals nor their own questions.
- A program that disappears while waiting frees its place within 5 seconds, and one that sends something during a wait is cut off. The service stops at once while someone waits.
- Four programs waiting for 12 seconds used 0 and 16 ms of processor time in two runs.

Still to be tested: File Explorer as the program that waits, and the cost of asking again for a screenful of folders on a large index.

### How much the index writes to the drive

Signals write nothing. Keeping the index up to date does, and did before. Measured with `--measure-writes` in `tests/service-unit`: one run on a GitHub machine, with an index of 20,000 files in 2,000 folders, five levels deep, alone on a virtual disk [M]. Each phase appended one byte to random files for a minute. Counted is everything Windows wrote to that disk, the file system's own data included.

| Changes on the indexed drive | Written in a minute | At that rate all day |
|---|---|---|
| None | 0.1 MB | 0.2 GB |
| None, index on the drive it describes | 0.04 MB | 0.05 GB |
| 1 file a second | 2.8 MB | 3.9 GB |
| 20 files a second | 29 MB | 40 GB |
| 200 files a second | 153 MB | 212 GB |

- **One changed file costs about 45 KB** when it is alone in its update, and 13 to 24 KB together with others.
- What was written with no changes was not separated from what Windows writes to any drive.
- Not known: how many changes a second a real system drive has on average over a day [A: few], and the cost with a larger index, which is probably higher because the changed records lie further apart [A].
- Two ways to write less, neither built: leave out records that did not change (an update now rewrites a file's name and every total above it even when they stay the same), and save less often while a drive is busy, which delays sizes a little.

## Rollback

The operation can be removed or refused at any time. Programs then fall back to asking again on a timer (A), or show older sizes until the next refresh.
