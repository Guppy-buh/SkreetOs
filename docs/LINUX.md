# SkreetOs on Linux (Steam Machine, Steam Deck)

The Windows app is built with WPF, which only exists on Windows. On Linux, SkreetOs is the same engine behind its web
interface, the one the phone uses. It runs on your computer and opens in your browser. What you copy is the source, so
you can edit SkreetOs there too.

It targets SteamOS 3 (x86_64, KDE Plasma desktop), and other 64-bit distributions should work the same way.

> **Its checks pass on the Steam Machine** (2026-12-21), as both `skreetos-personal` and `skreetos-work`, with no group skipped.
> That covers everything up to sync step 3. Steps 4 and 5 were added later and passed there too (step 5 on 2026-12-21).
> Run `bash run-linux.sh --test` after setup: it checks the parts that only exist on Linux.

## What works, and what doesn't

| Works | Only on Windows |
|---|---|
| Tasks, agents (Claude, Codex, Gemini, OpenCode), stop, queued messages, files | Voice, the pixel cat, themes |
| Live approvals for Claude | Terminals |
| Worktrees, and viewing their changes | The Review page: commit and merge, discard, auto-clean, restore |
| The orchestrator, NEEDS-YOU items, schedules that already exist or that the orchestrator makes | Session browser, usage, plugins, agent editor, settings pages |
| Using it from your phone, opening files that a chat names, the hub's update status | Opening at sign-in |

A finished task's worktree stays in `~/.local/share/skreetos/worktrees`. Merge its branch and remove it with git:

```bash
git merge skreetos/APP-001
git worktree remove ~/.local/share/skreetos/worktrees/...     # git worktree list shows the path
```

After that the task's worktree is missing, so no agent starts on the task again until you open it and choose **Use the
project folder** (or **Restore its worktree**, if SkreetOs has an archive of it). That keeps an agent from working in your
real project folder without you knowing.

The orchestrator's tasks, and new ones in a git folder, get a worktree of their own by default.

Which tasks a task waits on is set through the orchestrator here: "APP-002 waits on APP-001". The page shows it and asks before it
starts an agent on a waiting task. A schedule still runs, and leaves a **Needs you** card about it.

## Always-on Steam Machine hub (SKR-023)

Use this **instead of steps 1–6** for a dual-profile hub. The desktop instructions below are for
a single interactive user. These services never transfer accounts. Pairing a PC is a separate step
([below](#pair-a-pc)); the hub then keeps a read-only copy of that PC's projects, tasks and chat titles, but no chat messages.
Keep Home on Personal and the work PC on Work. Only pair the phone during this test.
To redeploy an existing hub (Steam Deck, `~/Projects/SkreetOs`), follow
[LINUX-DEPLOY-RUNBOOK.md](LINUX-DEPLOY-RUNBOOK.md) instead.

### Prepare the machine

1. In the Windows integration/wave-1 worktree, after commit, run
   `git bundle create "$HOME\skr023.bundle" integration/wave-1`. This contains the branch and its Git history.
   Keep it private. Transfer only that bundle to the Steam Machine desktop user's home as
   `~/skr023.bundle`. Never copy a PC home, app data, CLI folders or credentials.
2. In Desktop Mode open Konsole. You need Git, sudo access, systemd, internet and Tailscale
   signed in on the machine and phone. Enable MagicDNS and allow the phone to reach TCP 8377
   and 8378 on the hub through the tailnet. Keep other devices restricted by tailnet policy.
   Don't expose the ports via Funnel, reverse proxy or router forwarding. Run these checks.

```bash
git --version
systemctl is-enabled tailscaled
systemctl is-active tailscaled
tailscale ip -4
ss -ltn '( sport = :8377 or sport = :8378 )'
git clone -b integration/wave-1 ~/skr023.bundle ~/skr023-source
cd ~/skr023-source
git log -1 --oneline
```

Expect enabled, active, a tailnet address, no listeners and the expected commit. Resolve any
conflicts before continuing. Don't disable SteamOS read-only protection. If local user creation
or writing /etc/systemd/system is blocked, record the exact failing command and error (redact
private details) and stop. Don't run the app as root.

### Create two fresh users and build

Run once in Bash (type `bash` first if your shell is different). This refuses existing users and homes to avoid adopting anyone's data.
If interrupted, check which users were created before resuming. The two builds need space for
two SDKs. Each account has its own source, executable, projects and CLI installations.

```bash
(
  set -eu
  for u in skreetos-personal skreetos-work; do
    if getent passwd "$u" >/dev/null || sudo test -e "/home/$u" || sudo test -L "/home/$u"; then
      echo "Refusing existing account or home: $u"; exit 1
    fi
  done
  for u in skreetos-personal skreetos-work; do
    sudo useradd -m -U -s /bin/bash -d "/home/$u" "$u"
    sudo chmod 700 "/home/$u"
    sudo install -o "$u" -g "$u" -m 600 ~/skr023.bundle "/home/$u/skr023.bundle"
    sudo -u "$u" env -i HOME="/home/$u" USER="$u" PATH=/usr/local/bin:/usr/bin:/bin bash -ec '
      umask 077
      cd "$HOME"
      git clone -b integration/wave-1 skr023.bundle SkreetOs
      cd SkreetOs
      bash setup-linux.sh --yes
      bash run-linux.sh --test
    '
  done
)
```

Expect both builds and both test suites to pass. No CLI installed yet is fine. Ignore the desktop
launcher instructions for these dedicated accounts. Test that neither can browse the other home.
Both commands should print **Permission denied**.

```bash
sudo -u skreetos-personal ls /home/skreetos-work
sudo -u skreetos-work ls /home/skreetos-personal
```

For live agent tests run `sudo -iu skreetos-personal`, verify `whoami` and `echo "$HOME"`,
then install a CLI from step 5 and use its own interactive sign-in for Personal. Run
`bash ~/SkreetOs/run-linux.sh --check` and `exit`. Repeat with `sudo -iu skreetos-work`
and only the Work account. Before signing in as Work, set CLAUDE_CONFIG_DIR,
CODEX_HOME and GEMINI_CLI_HOME to the claude, codex and gemini subdirectories respectively
under ~/.local/share/skreetos-hub/accounts in that shell. Never paste keys into commands or copy login state. Stop if
unsure which account is active. Clone projects separately with Git under each user's ~/projects.
The default phone task folder is that user's projects directory.

### Enable and pair

From the original desktop account run the following. Review the unit first. Use a fresh
installation with no existing skreetos@.service. System services run independently of desktop
sessions. Each has a private /run directory for pairing and hook sockets. Service output is
discarded to keep private content out of the journal.

```bash
cd ~/skr023-source
cat linux/skreetos@.service
sudo install -m 0644 linux/skreetos@.service /etc/systemd/system/skreetos@.service
sudo systemctl daemon-reload
sudo systemctl enable --now skreetos@personal.service skreetos@work.service
systemctl is-enabled skreetos@{personal,work}.service
systemctl is-active skreetos@{personal,work}.service
systemctl show skreetos@{personal,work}.service -p User -p MainPID -p NRestarts
ss -ltn '( sport = :8377 or sport = :8378 )'
```

Expect both enabled and active, different users and PIDs, stable restart counts and only
loopback and tailnet listeners. Wait up to 30 seconds for Tailscale. If pairing fails,
check the above again and verify /run/skreetos-personal and /run/skreetos-work are mode 700.

```bash
pair_hub() {
  case "${1:-}" in personal|work) ;; *) echo "Choose personal or work"; return 2 ;; esac
  local u="skreetos-$1"
  sudo -u "$u" env -i HOME="/home/$u" XDG_RUNTIME_DIR="/run/$u" PATH=/usr/bin:/bin \
    "/home/$u/SkreetOs/linux/dist/skreetos" --hub "$1" --pair
}
pair_hub personal
```

1. On the phone with Wi-Fi off and Tailscale on, open the displayed Personal address
   (tailnet IPv4, port 8377). Enter the one-time code there only. Bookmark it as Personal.
   Create an unlaunched task named Personal-only. Never save or share codes.
2. Run `pair_hub work`. Use the same browser in a second tab. Use the machine's full
   MagicDNS name on port 8378. The page keeps each hub's sign-in in the browser's storage for that address and port, so neither
   hub ever receives the other's.
   Verify a code is required before entering the Work code. Bookmark as Work. Expect no
   Personal task. Create Work-only, reload both tabs and check each sees only its own task.
3. If the two hosts are distinct and your browser supports per-host deletion, clear only
   the Work hostname's site data in browser settings. Reload both. Work must require pairing
   and Personal must remain signed in. Pair Work again. Otherwise skip deletion. With CLIs configured, launch a harmless task per profile
   asking for just the output of whoami and pwd. Expect the corresponding user and project
   directory. Verify chats, history and settings stay separate. Stop testing if anything crosses.
4. Close Konsole and return to Gaming Mode. Reload both tabs and send a follow-up in each.
   When no jobs are active, reboot the machine normally. Before opening Desktop Mode, reload
   both bookmarks. Verify the saved tasks and sign-ins survived. A reboot interrupts active jobs.
   Repeat after a SteamOS update and recheck users and unit enablement if unavailable.
5. Disconnect phone Tailscale with Wi-Fi still off. Refresh each page and verify live data is
   unreachable. Reconnect and confirm both recover. Leave the machine powered and awake,
   including in Gaming Mode. A sleeping machine cannot serve the phone.

Hub config, database and uploads live under each user's `~/.local/share/skreetos-hub`.
The unit restarts a failed process after 15 seconds. Desktop app data stays separate.
For setup permission errors, run `stat -c '%A %U %n' . setup-linux.sh linux` and
`findmnt -T linux -no OPTIONS` in the failing checkout. Direct execution of a Windows
portable copy can fail before Bash starts because the executable bit is lost. Use
`bash setup-linux.sh`. If Bash itself starts, check the failing path and the new execution
probe. A noexec mount can block the built executable even when the script is readable.
Use a fresh user-owned Git checkout on an executable home filesystem.

**After the update that brings chats to the phone page (sync step 4), pair each phone once more with each hub.** The hubs no
longer use cookies, so the old sign-in doesn't count. Add each page to the Home Screen: iOS may forget the sign-in of a page
that is only a bookmark after a week without use.

### Hold the phone's ports with systemd

> Done on the Steam Machine on 2026-12-21. Do it with no agents running: it restarts both hubs.

Without this the hubs work as before, but while one is down, another program on the machine could take its port and the phone
would talk to that. The page and `--pair` say so until it's done. systemd opens the ports on every network the machine is on;
SkreetOs itself turns away callers from outside the tailnet. Never forward these ports.

From a checkout that has these files, after the hubs run a version that has them too. A hub with an older version ignores the
port it's handed, can't open its own and isn't reachable:

```bash
sudo install -m 0644 linux/skreetos-phone@personal.socket linux/skreetos-phone@work.socket /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl stop skreetos@personal.socket skreetos@work.socket
sudo systemctl stop skreetos@personal.service skreetos@work.service
sudo systemctl enable --now skreetos-phone@personal.socket skreetos-phone@work.socket
sudo systemctl start skreetos@personal.socket skreetos@work.socket
sudo systemctl start skreetos@personal.service skreetos@work.service
systemctl is-active skreetos-phone@personal.socket skreetos-phone@work.socket skreetos@personal.service skreetos@work.service
```

Expect `active` four times, and no more notice about the port on the page. If the sync sockets of *Pair a PC* aren't installed
yet, leave out the two lines that name `skreetos@personal.socket`. From now on, a phone that opens the page starts a stopped hub
again; to keep a hub off, stop its sockets too.

To undo it:

```bash
sudo systemctl disable --now skreetos-phone@personal.socket skreetos-phone@work.socket
sudo systemctl restart skreetos@personal.service skreetos@work.service
```

### Pair a PC

> The automatic checks for pairing pass on the Steam Machine (2026-12-21, both hub users). Do this with no agents running: it
> restarts both hubs.

A Personal PC pairs with the Personal hub, a Work PC with the Work hub, and nothing else. Until the socket units below are
installed, the hubs open no port for PCs. The ports are 8387 (Personal) and 8388 (Work). Let your PCs reach them in the
tailnet policy, and never forward them. systemd opens them on every network the machine is on; SkreetOs itself turns away
callers from outside the tailnet.

1. Bring each hub user's own checkout to a version that has this, rebuild it and run its checks:
   [LINUX-DEPLOY-RUNBOOK.md](LINUX-DEPLOY-RUNBOOK.md), 1.8. The program that automatic updates fetch isn't the one these
   commands start, so an old checkout doesn't know `--pair-pc`.
2. Install the socket units, from a checkout of that version. A socket can't start while its hub is running, so the hubs
   stop for a moment:

```bash
sudo install -m 0644 linux/skreetos@personal.socket linux/skreetos@work.socket /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl stop skreetos@personal.service skreetos@work.service
sudo systemctl enable --now skreetos@personal.socket skreetos@work.socket
sudo systemctl start skreetos@personal.service skreetos@work.service
systemctl is-active skreetos@personal.socket skreetos@work.socket skreetos@personal.service skreetos@work.service
```

   Expect `active` four times. From now on, stopping a hub's service isn't enough to keep it off: a PC that connects starts
   it again. Stop the socket too.

3. Print a link for the profile you want, here Personal:

```bash
sudo -u skreetos-personal env -i HOME=/home/skreetos-personal XDG_RUNTIME_DIR=/run/skreetos-personal PATH=/usr/bin:/bin /home/skreetos-personal/SkreetOs/linux/dist/skreetos --hub personal --pair-pc
```

4. On the PC, open **Settings → Connections → SkreetOs hub**, paste the link and click **Pair with hub**. Check the profile
   and address it shows, then click **Pair this PC**. That ties the PC to this hub, and starts copying: it refuses every other
   one until you click **Replace hub** there.
5. Chat messages stay on the PC until you click **Also copy chat messages** on that card. It says what is copied. **Stop copying
   chat messages** there deletes them on the hub.
6. The phone can only look at the PC until you click **Allow control from my phone** on that card. Then it can start, message and stop
   agents, answer approvals, change tasks and look at changed code there. What you ask while the PC is off waits on the hub. **Stop
   control from my phone** turns it off at once.
7. The PC shows this hub's tasks and chats, and those of your other PCs of the profile. It can only look at them until you allow it to
   use the hub: on the hub's page on your phone, open **Control** (below Usage in the round menu button), and tap **Allow…** at
   that PC. Anyone at that PC can then start, message and stop agents on the hub, answer their permission requests, change its tasks
   and look at changed code. **Take back** there ends it at once. Your other PCs stay view-only in Windows; the phone can control them.

The same command with `--list-pcs` instead of `--pair-pc` shows the paired PCs, their ids, when each last synced and how much of it
is copied here, and whether it may control this hub. `--allow-pc ID` and `--forbid-pc ID` give and take back that yes, as the phone's
page does. `--remove-pc ID` cuts one off at once and deletes its copies on the hub. The copies are in `sync/replica.db` in the
hub's data folder.

To undo the ports:

```bash
sudo systemctl disable --now skreetos@personal.socket skreetos@work.socket
sudo systemctl restart skreetos@personal.service skreetos@work.service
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
| OpenCode 2 | `curl -fsSL https://opencode.ai/v2/install \| bash` | run `opencode --standalone auth login` and follow it (Work: see [OPENCODE.md](OPENCODE.md)) |

Don't copy `~/.claude`, `~/.codex`, `~/.gemini`, `~/.local/share/opencode` or any key file from the PC. `bash run-linux.sh --check` shows what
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
| `--pair-pc`, `--list-pcs`, `--remove-pc ID` | pair a Windows PC with this SkreetOs, show the paired ones with their last sync, cut one off and delete its copies |
| `--allow-pc ID`, `--forbid-pc ID` | let a paired PC control this SkreetOs, and take that back |
| `--sync-port N` | accept PCs on this port, from this computer only: for trying pairing out |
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
- A file an agent names in its chat can be read on the page (`src/Remote/RemoteFiles.cs`), by a paired browser only. SkreetOs follows
  every link first and shows only text files that are really in that chat's own folder or worktree. It refuses `..`, `.git`,
  files whose name says they hold a password or key (`.env`, `*.pem`, `api-keys.txt`, `secrets.py`, `appsettings.Production.json`…), a private key in any other file, binaries and
  files over 1 MB. A chat that works in your home folder shows none. It goes by names, so a password in an ordinary file is shown.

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
