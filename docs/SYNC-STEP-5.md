# Brief: sync step 5, control from the phone through the hub

For the LEAD agent. Build this step only, not step 6. Finish it quickly, but polished.

Project: `C:\Users\Matthew\SkreetOs`. Work in the worktree `C:\Users\Matthew\SkreetOs-worktrees\feature-sync`, branch `feature/sync`.
Read CLAUDE.md first, then docs/SYNC.md: sections 4.4, 4.5, 6.1, 7.4 to 7.9, 9, 10, 12, 13, 14 and 17. The design decides. If it leaves
something open, take the simplest safe option and report it. Stop and ask about any major product or security decision.

## State now

- Steps 1 to 4 are in `main` (4015d54, 2026-12-21) and pushed, and both hubs run them. The hubs update themselves from `main`.
- Their Linux checks passed on the Steam Machine for both hub users, and P11 passed there by hand. The phone ports are held by systemd.
- The Personal PC is paired with the Personal hub and copies chat messages. The phone is paired with both hubs. The Work PC may be paired by now.
- The phone shows every computer's tasks, chats, needs and approvals by uid under `/api/v2`, to look at only (`SyncView`, `src/Web/app.js`).
  The hub's own items still use the first interface (`IRemoteHost`, numbers instead of uids).
- Live state already carries each chat's `TurnId` and each approval's id, which `chat.stop` and `approval.answer` need.
- Nothing of commands exists yet: no tables, no messages, no outbox.

## Build

1. **Permission first.** See *Control has to be allowed* below. Nothing else may work without it.
2. **The command core** (7.6): `command` and `result` messages, the hub's saved list with its states, the owner's saved ids and results for 30 days,
   at most once, lifetimes measured by the hub, cancelling while waiting, `Unknown` after a crash. Delivery comes before records and chat text.
   Unknown types and fields are refused.
3. **The commands** in the table of 7.6, with `expect` where it says so. The owner checks each against its own current data and `Domain.CanMove`.
   `task.launch` and `task.create` use the owner's saved model and permission mode. No command can name a path, set a permission mode, pass
   CLI arguments, change settings or allow for the whole chat.
4. **Queued messages** keep their command id. *Stop*, a failed turn or a recalled queue gives the final result *Not sent*, on Windows and on Linux.
5. **Keys in text** (4.5): the phone asks *Edit or Send anyway*. A command sent anyway is passed on live only: never in a file or log, and refused
   when the owner is offline. The hub deletes the text of every other command once it's finished.
6. **Attachments** (7.6): kept on the hub only until the result, expiry or cancelling. The PC fetches them over the sync port and checks size and
   SHA-256 before an agent gets them.
7. **A task's changes and diffs** (7.9): only while the PC is online, never stored anywhere on the hub, at most 4 at a time.
8. **The phone page:** the read-only notes on other computers' items become the real actions, and each shows its state (waiting, delivered, done,
   refused with the reason, not sent, unknown) and *Cancel* while it waits. Say so when a PC is offline and the message will wait. The hub's own items
   become reachable by uid the same way. Phone access straight to a Windows PC keeps today's interface.
9. **On the PC**, a message from the phone is shown as such, with its time.
10. Polish, and the docs, with a "What step 5 built" section in SYNC.md.

**Control has to be allowed (owner's choice when starting this task).** Until now a paired PC could only be looked at. A PC accepts commands through
the hub only after the owner says yes on its SkreetOs hub card ("Allow control from my phone"). Until then every command, attachment and
view of changes is refused by the PC itself, also when the hub sends it anyway, and the phone says where to allow it. The yes is
remembered on that PC for that hub; Unpair and Replace hub forget it; the card can turn it off again, which cancels what's still waiting.
It's separate from the yes for chat messages. The card says plainly what it allows: starting, messaging and stopping agents, answering permission
requests, changing tasks and viewing changed code. Test it, including a PC that was paired earlier.

## How to work

- Use subagents, and Codex if it's signed in, only where they save time or give a useful second opinion. Brief each one fully, rules included.
- As lead, commit the shared message types, tables and interfaces first. Then two parts can run in parallel, each in its own worktree and branch:
  A. commands, attachments and changes between hub and PC. B. `/api/v2` and the phone page. Only the lead edits shared files such as Store.cs,
  MainWindow.xaml and the project files.
- Raise the protocol's minor version. A step 4 PC or hub must keep syncing with a step 5 one, and the phone must say what to update.
- An agent that didn't write the code must review it, before and after the fixes, until a round finds nothing serious. Step 4 needed four
  rounds, and one of the last found the worst fault. Ask it for: a command that runs without the yes, twice, late or on the wrong chat or turn;
  a way to loosen permissions; profile mixing; stored keys or diffs; paths from the phone or the hub; lost results; races and endless retries.
  Each real finding gets a fix and a test that fails without it.

## Tests

C1 to C7, C9, C10 and S7, then P1, S2, S3, S6, C8, R6 and W1 to W4 again, now with commands. Check the phone page in a browser at phone size;
`dotnet run --project tests -- --sync-phone 8399` starts a made-up hub for that. Run the full Windows and Linux suites, `node --test tests/web` and
`build.ps1 -Check`. `--sync-records` takes `owner`, `copies`, `records1`, `records2` or `chats`, so its parts can run side by side; build first and
use `--no-build`, because parallel builds get in each other's way. Say plainly what was skipped or never ran on real Linux.

## Rules

- Made-up data and temporary folders only. Never the owner's live database, chats, transcripts, real hubs or real pairing. No real agent runs.
- Never print, log or commit keys, tokens or pairing links.
- Never stop, start or restart SkreetOs. Use `build.ps1 -Check` only.
- Commit on `feature/sync`. Do NOT merge into `main` or push without the owner's explicit yes: the hubs update themselves from `main`.
- Commands for the Steam Machine must not contain dollar signs; they get lost when pasted there.

## Done means

Tests pass, a last review round found nothing serious, everything is committed on `feature/sync`, and there is a short plain-language report: what
changed, test results, risks, choices made, exactly what the phone can now do to a PC, how to allow it and turn it off, exact steps to try it, whether
anything has to be paired or installed again, and what needs the owner's yes first. Include the checks to do by hand from 12.5 (4, 5, 6 and 9)
as short steps, and the commands to run the Linux checks on the Steam Machine from separate folders.
