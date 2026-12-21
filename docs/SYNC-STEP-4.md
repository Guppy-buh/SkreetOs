# Brief: sync step 4, chat text and live state on the phone

For the LEAD agent. Build this step only, not steps 5 and 6. Finish it quickly, but polished.

Project: `C:\Users\Matthew\SkreetOs`. Work in the worktree `C:\Users\Matthew\SkreetOs-worktrees\feature-sync`, branch `feature/sync`.
Read CLAUDE.md first, then docs/SYNC.md: sections 4.2 to 4.5, 5.1, 5.2, 7.4, 7.5, 7.7, 7.8, 9, 10, 12, 14 and 16. The design decides. If it
leaves something open, take the simplest safe option and report it. Stop and ask about any major product or security decision.

## State now

- Steps 1 to 3 are in `main` (5cce583, 2026-12-21) and pushed. Their Linux checks passed on the Steam Machine. The hubs update themselves from `main`.
- The Personal PC is paired with the Personal hub. The Work PC is NOT paired. Don't suggest pairing it until P1 to P13 all pass.
- P9 and P11 are open, and the phone's two-profile access needs both.
- Already there: the types `SyncMessage`, `SyncChatState`, `SyncPresence` and `SyncApproval` in `src/SyncRecords.cs`; the columns `sent_load` and
  `sent_next` in `chats`; `SyncFlow` for a session's messages; `SyncReplica` for the copies.
- The phone still signs in with a cookie (`src/Remote/RemoteServer.cs`), and its hub ports 8377 and 8378 aren't opened by systemd.

## Build

1. **Phone sign-in on the hub (P9), first.** The token goes in the browser's storage for its own address and in an `Authorization` header.
   `/api/events` becomes a streaming `fetch`. The hub sets no cookie, accepts none, and deletes an old one. Phone access straight to a
   Windows PC keeps its cookie.
2. **Phone ports from systemd (P11).** Socket units for 8377 and 8378, like the ones for the sync ports. A hub that updated itself before the
   units are installed must keep working and say what's missing.
3. **Chat text** (7.4): `load` and `next`, resending the last message, the newest 500 messages of chats active in the last 30 days, and
   catching up from the CLI transcript after time away. Only chats held in SkreetOs. Always through the secret filter. Tool calls as one
   line, never their output.
4. **Live state** (7.5): online, tone, activity, working, queued, waiting approvals. In memory only, never in a file.
   Approvals and live state go ahead of records and chat text.
5. **`/api/v2`** (7.8) and the phone page: every computer's tasks and chats, named by uid, with online or last seen and the age of the copy.
   Read-only for other computers' items: no sending, launching, answering approvals or diffs. That is step 5. Today's interface stays the same.
6. Deleting: chat text goes with the copies on Remove, Unpair and Replace hub, and after 30 days.
7. Polish: the card and the pairing question say whether chat messages are copied. Update the docs, with a "What step 4 built" section.

**Decided by the owner (2026-12-21): ask once.** Chat messages are copied only after the owner says yes on the SkreetOs hub card ("Also copy chat
messages"). Until then none leave the PC, also on one that was paired earlier; records and live state go on as usual. The answer is
remembered on that PC for that hub, so it isn't asked again after a restart or an update. Unpair and Replace hub forget it. The card also
has a way to turn it off again, which deletes the chat text on the hub. Test all of this, including that nothing is sent before the yes.

## How to work

- Use subagents, and Codex if it's signed in, only where they save time or give a useful second opinion. Brief each one fully, rules included.
- As lead, commit the shared message types and interfaces first. Then two parts can run in parallel, each in its own worktree and branch:
  A. phone sign-in, ports, `/api/v2` and the page. B. chat text and live state between PC and hub. Only the lead edits shared files such as
  Store.cs, MainWindow.xaml and the project files.
- Raise the protocol's minor version. A step 3 PC or hub must keep syncing records with a step 4 one.
- Have an agent that didn't write the code review it for profile mixing, tokens reaching the other profile, leaked secrets, lost or repeated
  messages, and races. Fix real findings, with a test for each, and have the fixes reviewed too.

## Tests

R6, R10, C8, P9, P11, then P1, S2, S3, S6 and W1 to W4 again, now with chat text. Check the phone page in a browser at phone size. Run the full
Windows and Linux suites and `build.ps1 -Check`. `--sync-records` takes `owner`, `copies`, `records1` or `records2`, so its parts can run side by side.
Say plainly what was skipped or never ran on real Linux.

## Rules

- Made-up data and temporary folders only. Never the owner's live database, chats, transcripts, real hubs or real pairing.
- Never print, log or commit keys, tokens or pairing links.
- Never stop, start or restart SkreetOs. Use `build.ps1 -Check` only.
- Commit on `feature/sync`. Do NOT merge into `main` or push without the owner's explicit yes: the hubs update themselves from `main`.
- Commands for the Steam Machine must not contain dollar signs; they get lost when pasted there.

## Done means

Tests pass, review findings are fixed, everything is committed on `feature/sync`, and there is a short plain-language report: what changed, test
results, risks, choices made, exactly what will be copied, and exact steps to try it. Include the commands for the new socket units, whether the
phone has to pair again with each hub, which step starts copying chat messages, and what needs the owner's yes first.
