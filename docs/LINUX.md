# SkreetOs on Linux (Steam Machine, Steam Deck)

The Windows app is built with WPF, which only exists on Windows. On Linux, SkreetOs is the same engine behind its web
interface, the one the phone uses. It runs on your computer and opens in your browser. What you copy is the source, so
you can edit SkreetOs there too.

It targets SteamOS 3 (x86_64, KDE Plasma desktop), and other 64-bit distributions should work the same way.

> **Not tried on a real Linux computer yet.** It was written and tested on Windows, and the Linux build was made there.
> Run `bash run-linux.sh --test` after setup: it checks the parts that only exist on Linux.

## What works, and what doesn't

| Works | Only on Windows |
|---|---|
| Tasks, agents (Claude, Codex, Gemini), stop, queued messages, files | Voice, the pixel cat, themes |
| Live approvals for Claude | Terminals |
| Worktrees, and viewing their changes | The Review page: commit and merge, discard, auto-clean, restore |
| The orchestrator, NEEDS-YOU items, schedules that already exist or that the orchestrator makes | Session browser, usage, plugins, agent editor, settings pages |
| Using it from your phone | Opening at sign-in |

A finished task's worktree stays in `~/.local/share/skreetos/worktrees`. Merge its branch and remove it with git:

```bash
git merge skreetos/APP-001
git worktree remove ~/.local/share/skreetos/worktrees/...     # git worktree list shows the path
```

## 1. Make the folder on Windows

In the SkreetOs folder:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\make-portable.ps1
```

This makes `dist-portable\SkreetOs`: the source, the setup scripts and the NuGet lock file. Build output, git history,
settings, chats and sign-ins stay behind, and it stops if a file looks like it holds a key. (With Git Bash or on Linux:
`bash scripts/make-portable.sh`.)

## 2. Copy it to the flash drive

Copy the whole `SkreetOs` folder to the drive, then eject the drive safely. FAT32, exFAT and NTFS are all fine: they drop
the "executable" mark from the scripts, which is why every command here starts with `bash`.

## 3. Copy it to your home folder on the Steam Machine

1. Switch to Desktop Mode: **Steam button > Power > Switch to Desktop**.
2. Plug the drive in and open it in Dolphin, the file manager. That mounts it, usually under `/run/media/`.
3. Drag `SkreetOs` into your home folder and choose **Copy Here**.

Don't run it from the drive: setup stops there, because programs can't be marked executable on it.

## 4. Set it up

Open Konsole. You need an internet connection.

```bash
cd ~/SkreetOs
bash setup-linux.sh
```

It checks for what SkreetOs needs, builds it and adds it to the application menu. It never uses `sudo`.

- **.NET 10 SDK** builds SkreetOs. If it's missing, setup offers to put it in `~/.dotnet` with Microsoft's installer.
- **Node.js** is only for Codex and Gemini. Install it with [nvm](https://github.com/nvm-sh/nvm), then `nvm install --lts`.
- **Git** gives tasks their own worktrees.

SteamOS's system partition is read-only, and updates replace what `pacman` put there. So don't unlock it for this: all of
the above lives in your home folder, which updates leave alone. If you'd rather use `pacman`, make a
[Distrobox](https://distrobox.it) container and do everything, including the CLIs, inside it.

## 5. Install and sign in to your agents

**No sign-in comes along on the drive, and none should.** Install the CLIs you want and sign in to each yourself, on the
Steam Machine:

| Agent | Install | Sign in |
|---|---|---|
| Claude Code | `curl -fsSL https://claude.ai/install.sh \| bash` | run `claude` and follow it |
| Codex | `npm install -g @openai/codex` | run `codex` and follow it |
| Gemini | `npm install -g @google/gemini-cli` | run `gemini` and follow it |

Don't copy `~/.claude`, `~/.codex`, `~/.gemini` or any key file from the PC. `bash run-linux.sh --check` shows what
SkreetOs finds.

## 6. Run it

```bash
bash ~/SkreetOs/run-linux.sh
```

Or start **SkreetOs** from the application menu, under Development. Your browser opens on it, already paired. Type a
project's folder in **New task** (such as `~/projects/app`) and SkreetOs remembers it.

SkreetOs runs as long as that terminal window does. **Ctrl+C** or closing it quits SkreetOs and stops its agents. Closing
only the browser tab doesn't; start SkreetOs again to get the tab back.

| Option | |
|---|---|
| `--folder DIR` | add a project folder |
| `--port N` | another port than 8377 (remembered) |
| `--no-browser` | print the address instead of opening it |
| `--check` | show the CLIs, Git and Node.js it finds |
| `--listen tailscale` or `all` | let your phone connect: over Tailscale, or also your home network (remembered; `--listen local` undoes it) |
| `--pair` | print an address and a code for the phone |
| `--build`, `--no-build`, `--test` | build only · start the last good build · run the Linux checks |

`SKREETOS_BROWSER=firefox` chooses the browser. Put these three script options first.

## 7. Edit it

Change the source in `~/SkreetOs`, quit SkreetOs and run `run-linux.sh` again: it rebuilds when the source changed. A build
that fails leaves the last good one in place, and `--no-build` starts it.

| Folder | |
|---|---|
| `src/` | the engine, shared with Windows; `src/Web/` is the interface |
| `linux/app/` | the Linux program around it |
| `linux/hook/`, `hook/` | the program Claude runs to ask for permission |
| `linux/tests/` | the checks |

An engine file used on Linux is listed in `linux/app/SkreetOs.Linux.csproj`; add new ones there. The Windows app
(`src/SkreetOs.csproj`, `tests/`, `build.ps1`) can't be built on Linux.

The folder has no git history. To keep track of your changes and bring them back, run `git init && git add -A && git commit
-m "From the PC"` before you start; later, `git diff` against that commit shows what to carry over.

**Copying a newer version over:** rename the old folder first. Copying onto it would overwrite your edits and keep files that
are gone. Your settings and tasks aren't in this folder, so they stay.

## Where things are

| | |
|---|---|
| Settings | `~/.config/skreetos/config.json` |
| Tasks, worktrees, archives, files from the phone | `~/.local/share/skreetos/` |
| The build | `~/SkreetOs/linux/dist/` |
| Menu entry | `~/.local/share/applications/skreetos.desktop` |

`$XDG_CONFIG_HOME` and `$XDG_DATA_HOME` are followed. To uninstall, quit SkreetOs and delete these and `~/SkreetOs`. Look for
unmerged work in the worktrees first.

## Security

- By default only this computer can connect, and a browser needs a code that works once. SkreetOs opens the page with one.
- Claude's agents start in **auto** mode, as on Windows: Claude decides which actions are safe. To be asked instead, quit
  SkreetOs and set `"Permission": "manual"` under `Tasks`, `Launch`, `claude` in `config.json`.
- SkreetOs checks the permission hook before every turn. On Windows it also keeps the file locked during the turn, which Linux
  can't do. So a program running as you could swap it during a turn. SkreetOs marks commands that touch it as high risk.

## Troubleshooting

| Problem | Try |
|---|---|
| `Permission denied` starting a script | Start it with `bash`: `bash run-linux.sh` |
| `$'\r': command not found` | Windows line endings got in: `sed -i 's/\r$//' *.sh scripts/*.sh` |
| "still on the flash drive" | Copy the folder to your home folder (step 3) |
| ".NET 10 SDK was not found" | Run `bash setup-linux.sh` again and answer `y` |
| The build can't download packages | It needs `api.nuget.org`. Check the connection and run it again |
| `No usable version of libssl` | OpenSSL 3 is missing. SteamOS should have it; in a container, install `openssl` |
| "… was not found" for an agent | Open a new terminal, see if the command runs there, then `bash run-linux.sh --check` |
| An agent fails at once | Run `claude`, `codex` or `gemini` once in Konsole: it's probably not signed in |
| "couldn't listen on port 8377" | Another program uses it: `--port 8400` |
| The page asks for a code | Run `bash run-linux.sh` again while SkreetOs runs: it opens the page with a new one |
| No browser opens | Open the address from the terminal, or set `SKREETOS_BROWSER` |
| Claude never asks for permission | It's in auto mode (see Security), or `--check` says approvals are off: run `--build` |
| Everything's gone after a SteamOS update | Your home folder isn't touched; run `bash setup-linux.sh` again |
