# ADR-012: Change notifications

**Status:** Proposed. Waiting for the maintainer to choose; nothing here is built  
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
| **Reveals** | Nothing new | That a size on the drive changed. Nothing new to someone who gets sizes and may list the drive | Nothing new, if access is checked again before each signal |
| **Work on a quiet drive** | Constant, for nothing | None | None |
| **Work on a busy drive** | Constant | The same as A, at the limited rate | Only for folders that really changed |
| **Service has to keep** | Nothing | One waiting request per program | A list of folders per program, compared with every update |
| **New code** | None in the service | One small operation | The most, and the hardest to secure: the list is remembered permission in all but name |

Not considered further:

- **Sending the changed path or the new size.** It would have to be checked against each user's rights at the moment of sending, and a mistake would leak directly.
- **Explorer watching the folders itself.** `ReadDirectoryChangesW` can watch a whole tree, but loses changes when its buffer overflows [D]. It would also put a watch on every folder shown inside Explorer.

## Recommendation: B

It is the simplest option that leaves a quiet computer alone, and it reveals nothing to a user who can already see sizes. C saves work only on busy drives, and can be added later if measurements show that matters: Explorer would still ask for sizes the same way.

How it would work:

1. A program that shows sizes asks the service to wait for a change on one or more drives.
2. The service answers when a folder total on one of them has changed, or when the drive became ready or unavailable. The answer holds the drive letter and nothing else. Changes that alter no size, such as renaming a file, cause no signal.
3. The program asks again for the folders it is showing, through the normal request with all its checks, and refreshes only those whose size is different.
4. Nothing changed for a minute: the service says so, and the program asks to wait again. This also finds programs that are gone.

## Choices for the maintainer

**1. Which option?** A, B or C. Recommended: **B**.

**2. How often may a signal come?** Recommended: **the first change at once, then at most one signal every 10 seconds per drive**. A copy into a quiet drive then shows up within a second or two, and a busy drive costs one round of questions every 10 seconds.

- Every 2 seconds: livelier on a busy drive, for five times the work.
- Every 30 seconds: less work, but sizes on the system drive are visibly behind.

**3. Who gets signals?** Recommended: **exactly those who get sizes**, checked again before each signal. While "show sizes to everyone" is off, only administrators get them. If it is turned off during a wait, the wait ends with "not permitted" at the next check, within 10 seconds, and Explorer clears its sizes.

- Everyone signed in: slightly simpler, but tells people who get no sizes when others are active, for no benefit to them.

## Consequences if B is chosen

- **Connections.** Waiting takes a connection of its own, because the protocol answers one request at a time. Today's limit is 8 per user and per Windows session, so waiting connections need a separate, small limit.
- **A drive with constant changes** gives a constant signal, one per interval.
- **The sort order** of a view sorted by size still changes only when the user refreshes or sorts again.
- **Not settled here:** how the adapter knows which folders are still on screen. It only sees Explorer ask for sizes. That belongs to Phase 4 and matters the same for A, B and C.

## Tests before it is accepted

- An ordinary user with the setting off gets no signal. With it on, they get one after another user's folder changes, and it holds only the drive letter.
- The setting is turned off during a wait: the wait ends as refused.
- Constant changes give no more signals than the chosen rate; a change that alters no size gives none.
- One user holding every waiting connection does not stop another user's signals or questions.
- A program that disappears while waiting frees its place, and the service stops promptly while others wait.
- CPU with an idle drive and several waiting programs is near zero.

## Rollback

The operation can be removed or refused at any time. Programs then fall back to asking again on a timer (A), or show older sizes until the next refresh.
