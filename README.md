# SkreetOs

A native Windows app for watching and driving AI coding agents in one window.

SkreetOs shows your **Claude Code**, **Codex**, **Gemini CLI** and **OpenCode** sessions, subagents, agent definitions and skills side by side. You can chat with several agents at once, give tasks to agents working in their own git worktrees, approve their actions live, and review and merge their changes. Everything runs locally. The Windows app opens no network port. Your phone reaches it only through a [SkreetOs hub](#your-other-computers), which this PC connects out to.

Built with WPF on .NET 10.

---

## Contents

- [Features](#features)
- [Requirements](#requirements)
- [Getting started](#getting-started)
- [Linux and Steam Machine](#linux-and-steam-machine)
- [Building](#building)
- [Project layout](#project-layout)
- [How it works](#how-it-works)
- [Where data lives](#where-data-lives)
- [Security notes](#security-notes)
- [Uninstall](#uninstall)

---

## Features

### Chat panes
- Each pane runs **Claude Code**, **Codex**, **Gemini CLI** or **OpenCode**. Pick one from the pane's model menu.
- **OpenCode** (version 2) uses whichever providers you connected inside it, OpenRouter included; their models are under **More models** in the same menu. It has three modes: **Read-only**, **Can edit in folder** (no commands) and **Allow all** (no checks). It can't ask you during a chat, so there is no "Ask first". Details: [docs/OPENCODE.md](docs/OPENCODE.md).
- Codex chats default to **GPT-6.3 Astra** with **medium** reasoning effort.
- Panes show live status, such as working, done or **Needs you**, reported by Claude Code hooks.
- **Status menu:** click or right-click the status label in a pane's header (or Tab to it and press Enter, Space or the menu key) for what you can do right now: **Stop**, **Move to QA**, **Move to Resolved** (with the usual **Undo**), **Review changes**, **Open terminal** and **Go to task**. Only what applies is listed. The task items need a pane that works on a task, **Review changes** needs the task to have a worktree, and a task can't be moved while one of its agents is working.
- **Helper models** add a short live status line to the pane header. They are small calls with no tools: Claude Haiku, Codex at low effort, or Gemini Flash-Lite. Under **Settings → Context → Helper models** you choose the order they're tried in and turn each one on or off. One that hits a usage limit or needs you to sign in is skipped for 10 minutes.
- **Pane size:** Ctrl+mouse wheel resizes one pane (60–200%) and Ctrl+Shift+wheel resizes all of them. Ctrl+0 / Ctrl+Shift+0 reset the size, and Ctrl+plus/minus step it. Each pane remembers its size.
- Each pane stays scrolled to the newest message, including after a resize or reopening it.
- **Files in a chat are links:** a file an agent names, such as `src\Foo.cs:42`, is clickable when it exists, in backticks and in plain text. If the chat's task changed it, it opens on the **Review** page at that line. Otherwise it opens in its usual program, at the line if that's an editor SkreetOs knows (VS Code and its relatives, Notepad++, Sublime Text, Zed, JetBrains). SkreetOs asks before opening anything outside the chat's folder or worktree. Programs and scripts are shown in Explorer, never run, and network shares aren't opened.
- **Secret warning:** if a message, an orchestrator request or a task prompt looks like it contains a key or password, SkreetOs asks before sending it: **Edit** or **Send anyway**. Only a masked form is shown. Messages from the phone are checked too.
- **Ctrl+Shift+J** (or Ctrl+K → **Next agent that needs you**) goes to the next pane with an error, a permission request or an unread reply, most urgent first. Press it again for the one after. If no pane needs you, it opens the status bar's list.

### Voice
- SkreetOs reads each new chat pane message aloud, one at a time, and says the pane's name when a different pane starts talking.
- There are six natural American voices: **Heart**, **Bella** and **Sarah** (female), **Michael**, **Fenrir** and **Puck** (male). They run on your PC, so no text leaves it. `build.ps1` downloads them once (about 330 MB). Your own prompts, code blocks and command output aren't read out.
- The speaker button in a pane's header mutes that pane. Choose the voice, speed and volume, or turn it off, under **Settings → Connections → Voice**. Ctrl+K also has **Turn voice off** and **Stop reading**.

### Live approvals
When a Claude agent wants to do something its permission mode doesn't allow, it **waits for you** instead of being refused. A card shows:
- the exact command, file or URL
- how risky it looks
- how long the agent will wait

It offers **Allow once**, **Allow for this chat**, **Deny** and **Deny and stop**. The request also appears in the status bar alerts (with a desktop notification) and in the command palette. If you don't answer within about 4½ minutes, the agent falls back to normal behaviour.

A **Codex** chat set to **Can edit in folder** never shows these cards, in Personal and in Work: SkreetOs allows what Codex asks for by itself. Set it to **Read-only** to get the cards back.

### Task queue and Tasks board
- Move the mouse to the **left edge** of the window to open the task queue. It shows today's focus: pinned tasks first, then priority, then your drag order.
- The **Tasks** page is a board with Backlog, In progress, QA and Resolved columns.
- **New task** (the rail's +, Ctrl+Shift+N or Ctrl+K) creates a task from a prompt. A helper model names it and sets its priority if you leave those blank.
- A task can start a Claude, Codex, Gemini or OpenCode agent right away or on a schedule (once, hourly, daily, weekdays or weekly). When the agent finishes cleanly, the task moves to **QA**. Only you can resolve, cancel or reopen a task.
- **A task can wait on others** in the same project: right-click it → **Waits on…**, or pick them in New task. The card then says, for example, *Waits on SKR-041* until that task is **resolved** (QA isn't enough, and reopening it brings the line back). A cancelled one is marked *needs attention*, because it will never be resolved: take it off the list or start anyway.
  - Starting an agent on a waiting task asks first: **Start anyway** or **Cancel**. That counts for the tasks it waits on then; one added before a later **Retry** is asked about again. A schedule still runs, and raises an alert. A follow-up to an agent that's already on the task isn't held back.
  - Nothing starts by itself when the wait is over. A task can't wait on itself, and loops are refused.
- Mentioning a task key (like `AGE-012`) in a new prompt offers to add that prompt to the task.
- Completing or cancelling a task shows **Undo** above the status bar for 10 minutes. It puts the task back as it was, including its schedules. (After **Commit and merge** it only reopens the task: the merge stays.)
- **Clean up** on the Tasks page suggests tasks that look finished, and why. Nothing happens until you click:
  - **Complete:** tasks in QA whose work is already merged, or that have nothing to merge and have been quiet for a day.
  - **Archive:** tasks in QA with unmerged work nobody has touched for a week, and closed tasks whose worktree is still on disk. The work is archived first, then the folder is removed.
  - **Keep** hides a suggestion until the task changes. Pinned and scheduled tasks, tasks that need you and tasks with a working agent are never suggested.

### Worktrees and Review
- With **Work in its own git worktree** ticked, the agent works on its own branch (`skreetos/<KEY>`) under `%USERPROFILE%\.skreetos\worktrees`, so your checkout is never touched. New task ticks it for a git folder. It's off, with the reason, for a folder that can't have one: no git repository, no commits yet, or a folder that isn't in the last commit. It follows the folder until you tick or untick it yourself. A task filed without starting an agent gets its worktree when its first agent is started or scheduled, also after a restart.
- A worktree starts from the last commit, without your uncommitted changes.
- **If a task's worktree folder is missing**, no agent starts, continues or is scheduled on it, on this PC or the hub, so none ends up in your real project folder. Start an agent on the task, or right-click it, to restore the worktree from its archive (if there is one) or to choose the project folder. Choosing the project folder keeps the branch and the archive. A one-off scheduled agent waits and tries again every 5 minutes.
- The **Review** page lists those tasks with the files changed (+/− counts) and a coloured diff.
- **Open plan** shows the project's plan file in place of the diff and follows changes to it. It uses the selected task's project (its worktree first), or the project of the chat pane you used last. It looks for `PLAN.md`, `IMPLEMENTATION_PLAN.md` or `IMPLEMENTATION-PLAN.md` in the project folder, `docs` and `.claude`, then for the newest `.md` file in `docs\plans`, `plans` or `.claude\plans`.
- **Commit and merge** commits the worktree, merges it into the branch it came from (if a merge conflicts, it is undone), removes the worktree and resolves the task. **Discard** deletes the worktree and its branch. Both need a second click to confirm.
- Every worktree is archived before it's removed: its unmerged commits, uncommitted edits and new files (not ignored ones). **Auto-clean** does this an hour after a task is closed, and archives are kept for 30 days. You can change both at the top of the Review page.
- **Reopening a task** offers to restore its archived worktree. It's also a tick box when you start an agent on the task, and in the task's right-click menu. The work goes into a new folder, on the task's branch if that hasn't moved and on a new one otherwise, so nothing you have is overwritten. Everything is checked before the task uses it. If a step fails, the half-made copy is removed and the archive stays as it was.

### Orchestrator
- A single chat (sidebar → **Orchestrator**) that sees every task and agent. It creates tasks, writes a full brief for each agent, starts agents (in parallel where possible), follows up and reschedules.
- Each task it creates gets its own git worktree when the folder can have one, so its agents don't get in each other's way or touch your checkout. Finished ones are on the **Review** page. Ask for the shared project folder if you want an agent to work there.
- It sees which tasks wait on others, and can set or clear that when you ask. It's refused when it tries to start a waiting task and tells you what it waits on, unless you ask it to start that task anyway.
- It raises **NEEDS YOU** cards for decisions only you can make. They appear on the Orchestrator page and at the top of the task queue, with **Open**, **Reply** and **Done** buttons.
- With **Watch agents** on, it also reacts when agents finish, ask a question or fail, using at most a few model turns per hour.

### Facts (shared context)
- Short notes that every chat receives, so you don't have to repeat yourself. There are three scopes: **About me**, **per project** and **per task**.
- They are plain Markdown files in `%USERPROFILE%\.skreetos\context`. Every `- ` line is one fact.
- Each chat gets at most about 800 tokens of facts, newest first, split fairly across the three scopes.
- Facts are checked again at every launch. A fact that looks like a secret or tries to steer the agent ("ignore previous instructions", fake system messages, download-and-run, disabling approvals) is **held back** and flagged on the Context page.

### Terminals
- **Ctrl+`** opens a terminal drawer below the chat panes. It runs real PowerShell 7, Windows PowerShell or Command Prompt in a ConPTY with full colour, and full-screen apps like vim or the Claude Code CLI work in it.
- Ctrl+Shift+` opens a new tab. Ctrl+wheel changes the font size. Select text to copy it, and Ctrl+V pastes.
- **Settings → Appearance → Terminal** sets the font (any installed fixed-width font), line height, cursor shape and blinking. Open terminals change at once. A program that asks for its own cursor shape still gets it.
- You can open a terminal in a pane's folder or a task's worktree from the palette, a task card or the Review page. Open terminals come back on the next launch.
- If a terminal still runs a program when you restart SkreetOs or choose **Quit** in the tray, SkreetOs names it and asks first. An idle shell doesn't ask. The window's X only hides the window, so terminals go on.

### Agents, skills, plugins and automations
- **Settings → Agents & subagents → Directory** searches local agent definitions and installed plugins.
- **Create agent** writes a native Codex TOML or Claude Code Markdown definition, with a live preview and starter prompts.
- **Subagent runs**, **Skills** and **Automations** pages. Automations run manually or on a schedule while SkreetOs is open (including from the tray), and keep their last 12 runs.
- **Settings → Plugins** checks the Gmail, Google Drive and Dropbox connections in Codex. **Use in chat** adds one to your draft.
- **Settings → ECC** runs [ECC](https://www.npmjs.com/package/ecc-universal)'s tools.

### Your phone, through the hub
- The hub's phone page: the task queue, agents and their chats, **Needs you**, live approvals, the orchestrator and **Usage** (plan limits and tokens, and each PC's as it last sent it). You can create, start and move tasks, message or stop agents, and answer approvals, on the hub and on each PC that allowed it. It updates live and reconnects by itself.
- **Photos, videos and files:** in an agent's chat, tap **+** to pick from your photo library, take a photo or video, or choose files. Up to 20 per message and 2 GB each, with thumbnails, upload progress and **Retry**.
- **Files an agent names** in a chat of the hub itself open as read-only text, at the line it named. Only text files in that chat's own folder or worktree are shown: no `.git`, no `.env`, keys or other likely secrets, nothing over 1 MB. Chats of your PCs say that their files can't be opened there.
- **Review changes** on a task with its own worktree shows its changed files, their +/− counts and a coloured diff. It's read-only: merging and discarding stay on the PC.
- **New task** ticks the worktree box for git folders on the hub, as on the PC. For a project on another computer the page can't tell, so there you tick it yourself. If a hub task's worktree folder is missing, its page offers to restore it or to use the project folder.
- A task that waits on others says so on its card. The phone only shows it; you change it on the computer the task is on. Starting its agent asks **Start anyway?** first.
- A PC does nothing from the phone until you click **Allow control from my phone** on its hub card (**Settings → Connections → SkreetOs hub**). Setup: [docs/LINUX.md](docs/LINUX.md#always-on-steam-machine-hub-skr-023). The short version, what each connection status means and what to check when the phone or a PC can't reach the hub: [docs/phone-hub-setup.md](docs/phone-hub-setup.md).
- Windows has no phone access of its own: the phone always goes through the hub, so a PC can't be reached while the hub is down.

### Your other computers
Only when this PC is paired with a [SkreetOs hub](docs/LINUX.md) on an always-on computer, such as a Steam Machine:
- **See** the tasks and chats of the hub and of your other PCs of the same profile, each computer in its own group with when it was last seen. They never count as this PC's own.
- **Use the hub** from here, once you've allowed this PC on the hub's phone page (the **Control** section, below Usage: in the sidebar on a computer, in the round menu button on a phone): message, start and stop its agents, answer their permission requests, change its tasks and look at changed code. **New task** then lets you choose where a task runs. The default stays this PC.
- Your other PCs are view-only here. Your phone can control them. Personal and Work never see each other.

### The cat
- A small pixel cat wanders around the window. It mostly sits, grooms and naps, and sometimes walks along the chat bar, visits a chart, a status pill or a button, or chases the mouse. It can walk off one edge and come back later, and it turns up on whichever page you open.
- It never presses, moves or changes anything. When it swipes at a button, what wobbles or falls is a drawn copy.
- Click the cat to pet it. That click doesn't reach whatever is under the cat, and if that was a control the cat then moves off it. It also moves if the mouse rests on it.
- **Settings → Appearance → Cat:** turn it off, pick a ready-made coat or your own pattern and hex colors, and choose how active it is (calm, normal or playful). Ctrl+K has **Hide the cat** too.
- It stops while the window is minimized or in the tray. If **Animation effects** are off in Windows, it just sits.

### Everything else
- **Settings → Connections → Sign-in status** shows whether Claude Code, Codex and OpenCode are signed in, using their own status commands (`claude auth status`, `codex login status`, `opencode auth list`). For OpenCode, **Copy sign-in command** gives you what to paste into a terminal to connect a provider. Gemini CLI has no such command, so it shows **Unknown** when installed. SkreetOs reads only the yes or no, never your account details or keys.
- System tray app that can start when you sign in (turn this off under **Settings → Connections**).
- Refreshes every 5 seconds while the window is open.
- Optional daily backup of tasks and history. See [Daily backup](#daily-backup).
- **Settings → Appearance:** light, dark or system mode, background themes including Liquid Glass, and a highlight color. Pick a swatch or type your own hex color, such as `#FF8800` (`src\Themes.cs`).

---

## Requirements

| | |
|---|---|
| OS | Windows 10/11 (x64) |
| Build | [.NET 10 SDK](https://dotnet.microsoft.com/download) |
| Agents (optional) | Any of: [Claude Code](https://docs.claude.com/en/docs/claude-code), Codex CLI, `npm install -g @google/gemini-cli` (then run `gemini` once to sign in), OpenCode 2 (its command line version, or OpenCode Desktop) |
| ECC page (optional) | Node.js plus `npm install -g ecc-universal` |

---

## Getting started

```powershell
git clone <this repo>
cd SkreetOs
.\Build SkreetOs.cmd       # builds into App\
.\Open SkreetOs.cmd        # starts App\SkreetOs.exe
```

On first launch, SkreetOs finds agent sessions in the default folders (see [Where data lives](#where-data-lives)). You can change any of those folders under **Settings → Connections**.

---

## Linux and Steam Machine

SkreetOs also runs on Linux, in your browser instead of a window of its own: tasks, agents, live approvals, worktrees and the orchestrator. `scripts\make-portable.ps1` makes a folder with the editable source to copy to a flash drive. [docs/LINUX.md](docs/LINUX.md) has the steps and what's missing there.

### Personal and Work

Each install is either **Personal** or **Work**, chosen on its first start and shown in the right sidebar, the title and the phone app. The two never share accounts, agents, chats, tasks, settings or history, and anything that isn't clearly one or the other is refused. Data from before profiles becomes Personal after a checked backup. See [docs/PROFILES.md](docs/PROFILES.md).

## Building

| Command | What it does |
|---|---|
| `powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Check` | Compile check only. `App\` is not touched. |
| `powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1` (or `Build SkreetOs.cmd`) | Full build into the app. |
| `dotnet build SkreetOs.slnx` | Plain solution build (Visual Studio / Rider work too). |
| `dotnet run --project tests` | Runs the console test suite. |
| `dotnet run --project tests -- --cat --live <folder>` | Checks the cat in a real window off-screen and saves pictures in the folder. |

**Updating while SkreetOs is running:** with SkreetOs closed, `build.ps1` publishes straight into `App\`. While it's running, the build is staged in `App\.update\` and **Restart to apply changes** appears in the bottom-left corner. Nothing restarts until you click it. Then SkreetOs copies the new build in after it closes and starts again (log: `%TEMP%\skreetos-update.log`). **Restart SkreetOs** in the tray, or `App\SkreetOs.exe --restart`, does the same thing.

**Settings → Connections → Updates** shows the running version, the last check and whether SkreetOs is up to date, building, ready to restart, waiting for idle or failed, with a short reason. A hub shows the same on its page under **Usage** ([docs/UPDATES.md](docs/UPDATES.md)).

> `App\` is build output only and is not in git. Never edit or copy files into it by hand. `CLAUDE.md` / `AGENTS.md` give coding agents the same rules.

---

## Project layout

```
SkreetOs/
├─ src/                 The WPF app (SkreetOs.csproj)
│  ├─ MainWindow.*.cs   One partial per page/feature (Tasks, Review, Orchestrator, Terminals…)
│  ├─ ChatPane.*.cs     Chat pane UI, runs, approvals, scaling
│  ├─ Providers.cs      ChatProvider base class plus the Claude/Codex/Gemini providers
│  ├─ OpenCode.cs       the OpenCode provider: its permission rules, models and sign-in command
│  ├─ ProviderStatus.cs Whether each agent CLI is signed in
│  ├─ Store*.cs         SQLite storage (runs, hook events, projects, tasks)
│  ├─ HookGuard.cs      Verifies and installs the hook executable
│  ├─ StatusPipe.cs     Named-pipe server that receives hook events
│  ├─ Cat/              The pixel cat: CatSprite (art and colors), CatBrain (what it does), CatLayer (the overlay)
│  ├─ Remote/           The phone web server (used by Linux and the hub), pairing, network rules, uploads, task diffs and the files a chat names
│  ├─ Sync/             The SkreetOs hub: pairing, the rules that refuse the wrong one, and the copies of records
│  ├─ Web/              The phone web app (plain HTML, CSS and JavaScript), served by Linux and the hub
│  └─ Terminal/         ConPTY, VT parser and terminal view
├─ hook/                SkreetOs.Hook.exe, the Claude Code hook that reports pane status
├─ tests/               Discovery.csproj, the console test runner
├─ linux/               SkreetOs for Linux: app, hook and tests (docs/LINUX.md)
├─ scripts/             make-portable: the folder for a flash drive
├─ setup-linux.sh       Sets SkreetOs up on Linux; run-linux.sh builds and starts it there
├─ get-voices.ps1       Downloads the voices once (run by build.ps1)
├─ build.ps1            Build / stage-update script
├─ Build SkreetOs.cmd   Shortcut for build.ps1
├─ Open SkreetOs.cmd    Starts the app, applying a staged update first if SkreetOs is closed
└─ SkreetOs.slnx        Solution file
```

**Adding another agent CLI:** subclass `ChatProvider` in `src\Providers.cs`.

---

## How it works

- **Discovery:** SkreetOs reads each tool's session files from disk (table below) and refreshes every 5 seconds.
- **Status from hooks:** Claude panes run with Claude Code hooks that start `SkreetOs.Hook.exe`. The hook sends each event to SkreetOs over a **local named pipe that only your Windows account can open**. The hooks are added next to your own, only report events, and never block or decide anything.
- **Storage:** `%USERPROFILE%\.skreetos\skreetos.db` (SQLite) holds runs, hook events, projects and tasks. Hook events don't store prompt text, and events older than 30 days are deleted.

---

## Where data lives

These are a **Personal** install's folders. A **Work** install keeps everything in folders of its own, agent CLI sign-ins included: see [docs/PROFILES.md](docs/PROFILES.md).

**Read from (configurable under Settings → Connections):**

| Tool | Folder |
|---|---|
| Claude Code (including the Claude desktop Code tab) | `%USERPROFILE%\.claude\projects` |
| Codex | `%USERPROFILE%\.codex\sessions` |
| OpenCode | `%USERPROFILE%\.local\share\opencode` (`opencode.db`, and `storage` from older versions) |
| Gemini CLI | `%USERPROFILE%\.gemini\tmp` |
| ECC | `%USERPROFILE%\.claude\ecc2.db`, `%USERPROFILE%\.claude\ecc\state.db` |

**Written by SkreetOs:**

| What | Where |
|---|---|
| Settings | `%USERPROFILE%\.skreetos\config.json` |
| History, tasks, projects | `%USERPROFILE%\.skreetos\skreetos.db` |
| This PC's key for its SkreetOs hub (if paired) | Windows Credential Manager, `SkreetOs sync (Personal)` or `SkreetOs sync (Work)` |
| Read-only copies of the hub's and your other PCs' records (if paired) | `%USERPROFILE%\.skreetos\sync\replica.db` |
| Daily backup of `skreetos.db` (if turned on) | `%USERPROFILE%\.skreetos\backups\skreetos.db` |
| Facts | `%USERPROFILE%\.skreetos\context\` |
| Task worktrees | `%USERPROFILE%\.skreetos\worktrees\` |
| Archived worktrees | `%USERPROFILE%\.skreetos\archives\worktrees\` |
| Downloaded voices | `%LOCALAPPDATA%\SkreetOs\voices\` |
| Verified hook copy | `%LOCALAPPDATA%\SkreetOs\hook\` |
| Which profile this install is | `%LOCALAPPDATA%\SkreetOs\install-profile.json` |
| Backup made before your data became Personal | `%USERPROFILE%\.skreetos-backups\` |
| Start at sign-in | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\SkreetOs` |

### Daily backup

Off by default. Tick **Settings → Connections → App settings → Back up tasks and history once a day** to keep one copy of `skreetos.db`. The last backup time and any error appear below the box.

- The first copy is made right away, then one each day while SkreetOs is running (the tray is enough).
- Each new copy is checked before it replaces the old one. If a backup fails, the old copy stays and SkreetOs tries again within an hour.
- It's on the same disk and covers only the database, not settings, facts or worktrees.

To restore it, quit SkreetOs from the tray. In `%USERPROFILE%\.skreetos`, move `skreetos.db`, `skreetos.db-wal` and `skreetos.db-shm` (if they're there) to another folder, then copy `backups\skreetos.db` into their place. With the backup turned on, the next day's copy replaces the one you restored from.

---

## Security notes

- **No network listener by default.** Hook events travel over a named pipe that only your Windows account can open.
- **No phone access of its own.** Only the hub serves the phone page, with its own pairing and checks ([docs/LINUX.md](docs/LINUX.md#security)).
- **SkreetOs hub** (nothing runs until you pair). The PC connects to the hub; the PC itself opens no port. Once paired, it copies your projects, tasks, agents, schedules, questions for you, the orchestrator chat and chat titles to the hub, and keeps them up to date. It also shows there what your chats are doing now and which approvals are waiting. Text that looks like a key is masked first. **The messages in your chats are copied only after you click Also copy chat messages** on the hub card, and you can stop and delete them there. **Your phone can use this PC through the hub only after you click Allow control from my phone** on that card: start, message and stop agents, answer approvals, change tasks and look at changed code. It can't pick a folder, a permission mode or a setting, and one click turns it off again. **The hub shows all of that to your other PCs of the same profile**, chat messages only if you said yes to that too, and no PC can control another. **This PC can use the hub only after you allow it on the hub's phone page**, and you can take that back there at any time. Files and sign-ins are never copied ([docs/SYNC.md](docs/SYNC.md)). **Unpair** deletes the copies.
  - The hub's link works once, for 10 minutes, and ends after five wrong tries. It carries the fingerprint of the hub's key, and the PC talks to nothing that can't prove it holds that key.
  - A Personal PC and a Work hub (or the other way round) refuse each other when pairing and on every connection, before anything is sent or changed. A PC that was paired once refuses every other hub, unless you click **Replace hub**, and then only one of the same profile.
  - The PC's random 256-bit token is in Windows Credential Manager. The hub keeps only its SHA-256 hash.
- **Hook integrity.** Claude never runs the hook from `App\`, because an agent working inside this repo could swap it. `build.ps1` builds the hook's SHA-256 into SkreetOs, and SkreetOs runs a verified, locked copy from `%LOCALAPPDATA%\SkreetOs\hook\`. If that copy doesn't match, SkreetOs replaces it from a matching build, or runs the turn without hooks and says so in the pane (`src\HookGuard.cs`).
- **Fact screening.** Facts that look like secrets or prompt injection are held back, so a line another program writes into a facts file can't take over later chats.
- **Secrets in messages.** What you type is checked on your PC before it's sent (`src\SecretWarning.cs`). Known key formats, passwords in addresses, values next to words like "password" or "token", and long random strings ask first. Placeholders, variable names and plain hashes don't. It's a safety net that can miss things: a password that is an ordinary word isn't noticed, and attached files, saved automations and terminals aren't checked. The warning is never logged.
- **Agents and secrets.** Every agent SkreetOs starts is told never to ask for secrets in chat or write them into files, even with facts turned off.
- **Approvals.** Agents ask before doing anything outside their permission mode, and you see the exact command, file or URL first. Except Codex set to **Can edit in folder**: SkreetOs allows its requests without asking you.

---

## Uninstall

1. Under **Settings → Connections**, untick **Start SkreetOs when I sign in** (or delete the `SkreetOs` value under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`).
2. Right-click the tray icon and choose **Quit**.
3. If this PC is paired with a SkreetOs hub, click **Unpair** under **Settings → Connections → SkreetOs hub** before quitting, or remove `SkreetOs sync (…)` in Windows Credential Manager.
4. Delete this folder, `%USERPROFILE%\.skreetos` and `%LOCALAPPDATA%\SkreetOs`.

---

Third-party: [Markdig](https://github.com/xoofx/markdig) (BSD-2-Clause, see `src/Markdig.LICENSE.txt`), [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx) (Apache-2.0, includes the GPL-3.0 eSpeak NG) and the [Kokoro](https://huggingface.co/hexgrad/Kokoro-82M) voice model (Apache-2.0).
