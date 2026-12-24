# Personal and Work

Every SkreetOs install is exactly one profile, **Personal** or **Work**, and the two never share anything: accounts,
agents, chats, tasks, settings or history. One computer account holds one profile. The home PC is Personal, the work PC
is Work, and the Steam Machine runs each profile under its own Linux user.

The profile is shown on every page: a badge above Command palette in the right sidebar (Work in its warning colour), the window's
title (**SkreetOs Personal** / **SkreetOs Work**), the tray icon's tooltip, notifications, and beside the title in the phone
web app.

## Choosing it

The first time this version starts, SkreetOs asks:

- **No SkreetOs data yet:** Personal or Work. The answer can't be changed later.
- **Data from before profiles:** it becomes Personal. SkreetOs backs it up, checks the backup, and only then marks the
  data Personal. If the backup fails, nothing changes and SkreetOs doesn't start. Work isn't offered: on a work computer
  with old data, move `%USERPROFILE%\.skreetos` away first.

Closing the question means no answer, and SkreetOs quits without writing anything.

On Linux, give it once: `bash run-linux.sh --profile personal` (or `work`). Started in a terminal without it, SkreetOs asks.
Without a terminal (a service, for example) it refuses until it's told.

## Where each profile keeps things

| | Personal (unchanged from before) | Work |
|---|---|---|
| Settings, history, facts, worktrees, archives | `%USERPROFILE%\.skreetos\` | `%USERPROFILE%\.skreetos-work\` |
| Phone uploads | `%LOCALAPPDATA%\SkreetOs\phone\` | `%LOCALAPPDATA%\SkreetOs-work\phone\` |
| Pasted pictures, helper scratch | `%TEMP%\SkreetOs\` | `%TEMP%\SkreetOs-work\` |
| Claude Code sign-in, settings, chats | `%USERPROFILE%\.claude\`, `.claude.json` | `.skreetos-work\accounts\claude\` |
| Codex | `%USERPROFILE%\.codex\` | `.skreetos-work\accounts\codex\` |
| Gemini CLI | `%USERPROFILE%\.gemini\` | `.skreetos-work\accounts\gemini\.gemini\` |
| OpenCode sign-ins, settings, chats | `%USERPROFILE%\.local\share\opencode\`, `.config\opencode\` | `.skreetos-work\accounts\opencode\` |
| Phone sign-in cookie (Windows; a hub uses none) | `skreetos` | `skreetos-work` |

On Linux the data folders are `~/.local/share/skreetos[-work]` and `~/.config/skreetos[-work]`, and the install's own files
(the hook and `install-profile.json`) are in `~/.local/share/skreetos-install`. Older Linux builds kept them in
`~/.local/share/skreetos`; SkreetOs reads the record there once and moves it.

Shared by both, because it's the install rather than anyone's data: the verified hook program and the downloaded voices
(`%LOCALAPPDATA%\SkreetOs\hook`, `voices`), and `%LOCALAPPDATA%\SkreetOs\install-profile.json`, which records the profile
and this install's random `deviceId`. Sync uses it to tell a profile's computers apart ([SYNC.md](SYNC.md)). It's only sent to the hub this PC is paired with, and from there to that hub's other PCs.

For Work, SkreetOs sets `CLAUDE_CONFIG_DIR`, `CODEX_HOME` and `GEMINI_CLI_HOME` on itself, so every agent, helper model and
terminal it starts uses Work's account folders. Sign in to each CLI once, in a SkreetOs terminal on the Work install.
SkreetOs never copies, syncs or writes a sign-in anywhere.

OpenCode is the exception: it only follows the general `XDG_…` variables, which git and other programs read too, so SkreetOs
sets those on OpenCode alone. A plain `opencode` typed in a Work terminal is therefore Personal's. To connect a provider for
Work, use **Settings → Connections → Copy sign-in command** and paste that. See [OPENCODE.md](OPENCODE.md).

## Windows chat defaults

Work opens Chat and uses Codex with GPT-6.3 Astra, Medium effort and Can edit in folder for new panes. On startup it puts a matching saved pane first. If none matches, it adds a pane when space allows. At the pane limit it keeps all saved chats. Personal starts new panes with Claude.

## New task defaults

Each profile starts New task (on the PC, the hub and the phone) with its own agent and settings:

| | Agent | Model | Effort | Permission |
|---|---|---|---|---|
| Personal | Claude Code | Opus 5.6 (`claude-opus-5-6`) | Medium | Auto |
| Work | Codex | GPT-6.3 Astra | Medium | Can edit in folder |

They're set once, when a version with them first starts (`"Defaults"` under `Tasks` in `config.json` records it). After
that, whatever you choose is kept. On Personal, a Claude chat with no model or effort chosen also uses Opus 5.6 at medium;
Work leaves that to Claude Code. Opus 5.6 needs Claude Code 2.1.354 or later.

## How it keeps them apart

The profile is written in four places, and they all have to agree:

1. `install-profile.json`: which profile this install is.
2. `profile.json` in the data folder.
3. The database's SQLite `application_id` (`SkP1` / `SkW1`), so a copied `skreetos.db` still says whose it is.
4. `"ProfileId"` in `config.json`.

Anything unmarked is from before profiles and counts as Personal. SkreetOs refuses, and says why, when:

- it can't tell which profile it is (no answer, or a mark that can't be read);
- the marks disagree, or a database or settings file belongs to the other profile;
- Work finds unmarked data, or a profile would start on an account that already has the other one's data;
- an agent, terminal or CLI would start in one of the other profile's folders (links and junctions are followed), or with
  account variables pointing at the other profile's folders;
- a history folder under Settings → Connections leads into, or contains, the other profile's folders;
- a database backup would copy the other profile's database, or copy over it.

`tests/ProfileTests.cs` checks all of this, on Windows and in the Linux checks.

## The backup before the change

`%USERPROFILE%\.skreetos-backups\before-profiles-<date>-<time>\` (Linux: `~/.local/share/skreetos-backups/…`):

- `data\`: everything in `.skreetos` except task worktrees, with `skreetos.db` as one consistent copy.
- `phone\`, `agent-dashboard\`: phone uploads, and settings from SkreetOs's old name, if there were any.
- `manifest.json`, written last: every file's size and SHA-256, the database's schema version and the number of rows in
  each table.

Before anything is marked, the whole backup is read back and compared with the manifest, and the database copy gets an
integrity check. Task worktrees are git checkouts that this change doesn't touch; the manifest lists them as not copied.
The agent CLIs' folders aren't copied either: they hold sign-ins and aren't changed.

To go back to the data exactly as it was, quit SkreetOs, put the backup's `data\` contents back in `%USERPROFILE%\.skreetos`
and delete `%LOCALAPPDATA%\SkreetOs\install-profile.json`. A build from before profiles ignores the marks.

## The backup before the database gets ready for sync

The first start of a version with sync's groundwork changes the layout of `skreetos.db` (schema version 5). Before that, it saves a
checked copy as `backups\skreetos-before-sync-<date>-<time>-<random>.db` in the profile's data folder. If the copy can't be made, the
database stays as it was, tasks go on working, SkreetOs says so, and it tries again at the next start. The version before can
still open the changed database.

Nobody else can write to the database from the start of the backup until the change is complete, and the change happens
completely or not at all. A database from a much older SkreetOs (before schema version 4) isn't opened without the backup, because
this version can't work with it unchanged.

Schema version 6 only adds three empty tables for pairing with a hub. A database already at version 5 gets no second backup for that.

To go back, quit SkreetOs, move `skreetos.db`, `skreetos.db-wal` and `skreetos.db-shm` (if they're there) to another folder, and copy the
backup into their place as `skreetos.db`. Tasks made after the backup aren't in it.

## Changing a computer's profile

Not from inside SkreetOs. Quit it, move that profile's data folder (and its `-backups` folder) somewhere else, delete
`install-profile.json`, and start SkreetOs again.
