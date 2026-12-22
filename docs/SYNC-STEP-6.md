# Brief: sync step 6, the hub and other PCs in Windows

For the LEAD agent (Claude Opus 5.6, high effort). This is the last sync step. Finish it quickly, but polished.

Project: `C:\Users\Matthew\SkreetOs`. Work in the worktree `C:\Users\Matthew\SkreetOs-worktrees\feature-sync`, branch `feature/sync`. Start with
`git merge --ff-only main` there, then commit this brief if it isn't yet. Read CLAUDE.md first, then docs/SYNC.md: sections 4, 6, 7, 9, 10, 11, 12,
14, 16, 17 and 18. The design decides. If it leaves something open, take the simplest safe option and report it. Stop and ask about any other
major product or security decision.

## The owner's choice: see everything, control only the hub

| From the Windows app | See | Control |
|---|---|---|
| This PC's own tasks and agents | as today | as today |
| The hub's own (the Steam Machine) | yes, new | **yes, new**, once allowed |
| Other PCs of the same profile | yes, new | **no**; the phone can, as today |

Nothing moves: every task runs on the computer it belongs to, and the person picks where a new one runs. The default stays this PC.
The phone keeps everything it can do now. PC-to-PC control may come later as its own step; don't build it or leave a half-open way to it.

## State now

- Steps 1 to 5 are in `main` (c419839, 2026-12-21) and pushed. The hubs update themselves from `main`.
- The owner reported that step 5's Linux checks passed on the Steam Machine. A message from the phone through the hub reached a chat on the PC, once.
- The other checks by hand (12.5: 4, 5, 6 and 9) were skipped by the owner's choice, so approvals, stopping, sleep and wake, and removing a PC
  have only passed in automated tests.
- Each PC already keeps copies of the hub's and the other PCs' records in `sync/replica.db`, and shows them nowhere.
- Live state and chat messages go from a PC to its hub only. The hub doesn't pass them on, and doesn't send its own.
- The command core exists (`SyncCommand`, `SyncHubCommands`, `SyncCommands`), and the hub can already carry out commands for its own things
  (`linux/app/WebHost.cs`). Only the phone can give them. Protocol 1.3, database version 9.

## Build

1. **Pass on what's needed to see.** The hub sends its own live state and chat messages, and those of its PCs, to the profile's other PCs. Send a
   chat's messages when someone opens it, not all of them to everyone, unless you find a good reason and report it. A PC's messages go to
   other PCs only under a yes that says so: read what *Also copy chat messages* says now. If it only speaks of the hub and the phone, change the
   text and ask again, also on PCs that said yes before; until then other PCs see the chat without its messages.
2. **Show it in Windows** (section 11). Other computers' tasks and chats get their own group, labelled with the computer's name, online or last
   seen, and the age of the copy. They look like SkreetOs's own, work in light and dark and with a keyboard, and can be folded away. Without a pairing the
   app looks exactly as it does now.
3. **Keep them apart from this PC's own.** They never count towards the agent limit, schedules, worktree cleanup, alerts for your own panes or
   prompt routing, and this PC's orchestrator doesn't act on them.
4. **Permission first for control.** The hub refuses every command from a PC until the owner allows that PC on the hub, once. Nothing about this may
   work without it. See below.
5. **Control the hub's own things from Windows:** message, start and stop agents, answer approvals once, create and change tasks, attach files, and view a
   task's changes. Use the commands, checks and wording of step 5 again, with its `expect` values, at most once, and results. *New task* gets a choice of
   computer: this PC, or the hub with its projects. The hub's own saved model and permission mode are used.
6. **When the hub is offline** nothing can be sent to it, and the app says so. Don't build a waiting list on the PC. A lost answer is asked for again with
   the same id, so nothing runs twice.
7. **Keys in text** (4.5): ask *Edit or Send anyway*, as on the phone. Never write the text of such a command to a file or log.
8. **Other PCs stay view only.** No buttons, and the hub refuses a command from a PC that names anything but the hub itself, whatever the PC sends.
   Say in the app that the phone can control them.
9. **On the hub**, a message from a PC is marked with that PC's name and its time, as the phone's are.
10. Polish, and the docs: README, docs/LINUX.md, and a "What step 6 built" section in SYNC.md with its status line.

**Allowing a PC on the hub (the owner confirms this by starting the task).** Pairing alone doesn't give a PC control. The yes is given on the
hub's phone page, per PC and by name, and can be taken back there; if a command for the terminal is easy to add, offer it too. It's off until then, also for PCs
that are already paired. The text says plainly what it allows: anyone at that PC can start, message and stop agents on the hub, answer their
permission requests, change tasks and view changed code. Taking it back works at once and stops what hasn't started. Removing or pairing the
PC again forgets the yes. Commands can't name a path, set a model or permission mode, pass CLI arguments, change settings or allow
for the whole chat. A PC can never give itself or another computer the yes.

## How to work

- Use subagents, and Codex if it's signed in, where they save time or give a useful second opinion. Brief each one fully, rules included.
- As lead, commit the shared message types, tables and interfaces first. Then two parts can run in parallel, each in its own worktree and branch:
  A. the hub: passing on, the yes, and commands from a PC. B. the Windows screens on made-up data. Only the lead edits shared files such as Store.cs,
  MainWindow.xaml and the project files.
- Raise the protocol's minor version. A step 5 PC or hub must keep syncing with a step 6 one, and the app must say what to update.
- An agent that didn't write the code must review it, before and after the fixes, until a round finds nothing serious. Ask it for: a command from
  a PC that runs without the yes, twice, late, or on another PC; Personal and Work mixing; messages reaching a PC that shouldn't get them; stored keys or
  diffs; another computer's items treated as this PC's own; a frozen window; lost results; races and endless retries. Each real finding gets a
  fix and a test that fails without it.

## Tests

- New ones for everything under *Build*, above all: no yes, yes taken back, a PC naming another PC, an old PC or hub, the hub going offline halfway, and
  other computers' items left out of every rule in 3.
- Then the whole plan of section 12 again: P, S, R, C and W.
- The Windows screens in a test window with made-up data, light and dark, with pictures you look at yourself (`tests/SyncCardLive.cs` shows how).
  The phone page in a browser at phone size: `dotnet run --project tests -- --sync-phone 8399` starts a made-up hub.
- The full Windows and Linux suites, `node --test tests/web` and `build.ps1 -Check`. `--sync-records` takes `owner`, `copies`, `records1`, `records2`,
  `chats` or `commands`, so its parts can run side by side; build first and use `--no-build`.
- With 6,000 tasks and several computers the window stays smooth. Say plainly what was skipped or never ran on real Linux.

## Rules

- Made-up data and temporary folders only. Never the owner's live database, chats, transcripts, real hubs or real pairing. No real agent runs.
- Never print, log or commit keys, tokens or pairing links.
- Never stop, start or restart SkreetOs. Use `build.ps1 -Check` only.
- Commit on `feature/sync`. Do NOT merge into `main` or push without the owner's explicit yes: the hubs update themselves from `main`.
- Commands for the Steam Machine must not contain dollar signs; they get lost when pasted there.

## Done means

Tests pass, a last review round found nothing serious, everything is committed on `feature/sync`, and there is a short plain-language report: what
changed, test results, risks, choices made, what Windows can now see and control, how to allow a PC on the hub and take it back, exact steps to try it,
whether anything has to be paired or installed again, and what needs the owner's yes first. Include the commands to run the Linux checks on the Steam
Machine from separate folders, and the checks of 12.5 worth doing by hand. The owner skipped 4, 5, 6 and 9 after step 5: list them as optional.
