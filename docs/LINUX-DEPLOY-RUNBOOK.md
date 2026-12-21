# Steam Deck hub deploy runbook (SKR-028)

Deploys `integration/wave-1` to the always-on hub on the Steam Deck
(`steamdeck.tail193728.ts.net`, `100.68.117.83`). Work through the parts in order. Each command block is meant to be
pasted into **Konsole on the Deck, as the desktop user** (normally `deck`) unless it says Windows. Type `bash` first if
your shell isn't Bash. docs/LINUX.md has the first-time hub install. docs/UPDATES.md explains how updates from main work.

**Already done on the Deck:** the users `skreetos-personal` and `skreetos-work` exist (homes mode 700),
`skreetos@.service` is installed, and `skreetos@personal` and `skreetos@work` are enabled, active and listening on
loopback only.

**Decided:** the hub's desktop checkout is `~/Projects/SkreetOs`, not `~/skr023-source`. `~/skreetos-hub-setup.sh` reads
the unit from `~/Projects/SkreetOs`.

Where the code actually runs: the services start `/home/skreetos-<profile>/SkreetOs/linux/dist/skreetos`, each user's
**own** checkout and build. `~/Projects/SkreetOs` only supplies the unit file. So Part 1 updates all three checkouts.

Rules for every part:

- Never paste a token, password or pairing code into a command line, a file in a repo, or a chat. The commands below
  read secrets with a hidden prompt.
- Never run the app as root, and don't copy files between the two hub users.
- If a step's output doesn't match **Expect**, stop there. Note the command and error, leaving out private details.

---

## Part 1: Bring the checkouts up to integration/wave-1 and restart

### 1.1 Windows: make the bundle (already made for this release)

In PowerShell:

```powershell
git -C C:\Users\Matthew\SkreetOs-wave-1 log -1 --oneline integration/wave-1
git -C C:\Users\Matthew\SkreetOs-wave-1 bundle create "$HOME\skreetos-wave-1.bundle" integration/wave-1
git -C C:\Users\Matthew\SkreetOs-wave-1 bundle verify "$HOME\skreetos-wave-1.bundle"
```

**Expect:** the tip is the commit that added this runbook ("Add Steam Deck hub deploy runbook…"). Verify ends with
`The bundle records a complete history.` and `…bundle is okay`. Write down the short commit ID: you'll check for it on the
Deck. The bundle holds the branch and its Git history only, with no settings, sign-ins or tokens. Keep it private anyway.

### 1.2 Windows: send it over Tailscale

```powershell
tailscale file cp "$HOME\skreetos-wave-1.bundle" 100.68.117.83:
```

**Expect:** no output, exit code 0. The IP works even if MagicDNS is broken. `steamdeck:` works too once Part 2 passes.

### 1.3 Deck: receive it

```bash
sudo tailscale file get ~
sudo chown "$USER:$USER" ~/skreetos-wave-1.bundle
chmod 600 ~/skreetos-wave-1.bundle
ls -l ~/skreetos-wave-1.bundle
```

**Expect:** `-rw------- 1 deck deck … skreetos-wave-1.bundle`. If the file is missing, the transfer hasn't arrived yet.
Wait a few seconds and run `sudo tailscale file get ~` again. It writes as root because of `sudo`, which is why the
`chown` is needed.

### 1.4 Deck: check the desktop checkout before touching it

`git bundle verify` must run inside a repository, so run it in `~/Projects/SkreetOs`.

```bash
cd ~/Projects/SkreetOs
git rev-parse --is-inside-work-tree
git status --short
git branch --show-current
git log -1 --oneline
git bundle verify ~/skreetos-wave-1.bundle
```

**Expect:** `true`, **no** `git status` lines, then the current branch and commit, and finally
`The bundle records a complete history.` and `… is okay`.

- If `git status` lists changes, keep them before going on: `git stash push -u -m "before wave-1"` (or commit them on
  their own branch).
- If it says `not a git repository`, rename the folder (`mv ~/Projects/SkreetOs ~/Projects/SkreetOs.old`) and run
  `git clone -b integration/wave-1 ~/skreetos-wave-1.bundle ~/Projects/SkreetOs`. Then skip to the last line of 1.6.

### 1.5 Deck: compare run-linux.sh in the two checkouts (before switching)

```bash
diff -u ~/skr023-source/run-linux.sh ~/Projects/SkreetOs/run-linux.sh; echo "diff exit: $?"
diff -u --strip-trailing-cr ~/skr023-source/run-linux.sh ~/Projects/SkreetOs/run-linux.sh >/dev/null; echo "ignoring CR: $?"
git -C ~/Projects/SkreetOs fetch ~/skreetos-wave-1.bundle "+integration/wave-1:refs/remotes/bundle/integration/wave-1"
git -C ~/Projects/SkreetOs show refs/remotes/bundle/integration/wave-1:run-linux.sh | diff -u ~/skr023-source/run-linux.sh -; echo "incoming vs skr023: $?"
```

**Expect:** `run-linux.sh` hasn't changed on `integration/wave-1` since SKR-023, so the last line must print
`incoming vs skr023: 0` with no diff. The first diff is the difference you already know about:

- `ignoring CR: 0` means it's only Windows line endings (`\r`). That's harmless, and the switch fixes it.
- Otherwise it's a real edit in `~/Projects/SkreetOs`. If you want to keep it, save it first:
  `diff -u ~/skr023-source/run-linux.sh ~/Projects/SkreetOs/run-linux.sh > ~/run-linux-local.patch`.
  The switch below replaces it with the wave-1 version.

### 1.6 Deck: switch ~/Projects/SkreetOs to integration/wave-1

```bash
cd ~/Projects/SkreetOs
git fetch ~/skreetos-wave-1.bundle "+integration/wave-1:refs/remotes/bundle/integration/wave-1"
git rev-parse --verify -q integration/wave-1 >/dev/null && git log --oneline refs/remotes/bundle/integration/wave-1..integration/wave-1
git switch integration/wave-1 2>/dev/null || git switch -c integration/wave-1 refs/remotes/bundle/integration/wave-1
git merge --ff-only refs/remotes/bundle/integration/wave-1
git log -1 --oneline
diff -u ~/skr023-source/run-linux.sh run-linux.sh && echo "run-linux.sh matches"
```

**Expect:** the `git log …..integration/wave-1` line prints **nothing** (no local commits would be left behind). If it
prints commits, stop: they exist only on the Deck. The switch and merge succeed. `git log -1` shows the commit from 1.1,
followed by `run-linux.sh matches`. If `--ff-only` says `Not possible to fast-forward`, stop: the local branch has gone
its own way.

### 1.7 Deck: re-run the setup so the installed unit matches

Read the setup script first. It's yours and isn't in the repo, so check what it does again:

```bash
grep -nE 'useradd|Refusing|Projects/SkreetOs|skr023|install .*service|daemon-reload|enable|restart' ~/skreetos-hub-setup.sh
```

- If it only installs the unit from `~/Projects/SkreetOs` and reloads systemd, run it: `bash ~/skreetos-hub-setup.sh`.
- If it also creates users and refuses existing ones (like the script in docs/LINUX.md), **don't** run all of it.
  Run this equivalent of the unit part instead:

```bash
cat ~/Projects/SkreetOs/linux/skreetos@.service
sudo install -m 0644 ~/Projects/SkreetOs/linux/skreetos@.service /etc/systemd/system/skreetos@.service
sudo systemctl daemon-reload
```

Either way, confirm:

```bash
diff -u ~/Projects/SkreetOs/linux/skreetos@.service /etc/systemd/system/skreetos@.service && echo "unit matches"
systemctl cat skreetos@personal.service | grep ExecStart
```

**Expect:** `unit matches` and
`ExecStart=/home/skreetos-%i/SkreetOs/linux/dist/skreetos --hub %i --update-main`.

### 1.8 Deck: update and rebuild each hub user's own checkout

Each user gets its own copy of the bundle, then fast-forwards, builds and runs the Linux tests as that user. The running
service keeps its old build until the restart in 1.9.

```bash
(
  set -eu
  for u in skreetos-personal skreetos-work; do
    echo "== $u"
    sudo install -o "$u" -g "$u" -m 600 ~/skreetos-wave-1.bundle "/home/$u/skreetos-wave-1.bundle"
    sudo -u "$u" env -i HOME="/home/$u" USER="$u" PATH="/home/$u/.dotnet:/usr/local/bin:/usr/bin:/bin" bash -ec '
      umask 077
      cd "$HOME/SkreetOs"
      test -z "$(git status --short)" || { echo "Local changes in $HOME/SkreetOs, stopping"; git status --short; exit 1; }
      git bundle verify -q ../skreetos-wave-1.bundle
      git fetch -q ../skreetos-wave-1.bundle "+integration/wave-1:refs/remotes/bundle/integration/wave-1"
      git switch -q integration/wave-1
      git merge --ff-only -q refs/remotes/bundle/integration/wave-1
      git log -1 --oneline
      bash run-linux.sh --build
      bash run-linux.sh --test
    '
  done
)
```

**Expect** for each user: the commit from 1.1, `Built into /home/skreetos-…/SkreetOs/linux/dist`, and the Linux checks
passing. A test failure stops the loop before the second user. Leave the services alone and report the error.

### 1.9 Deck: restart both hubs and check them

First make sure no agent is working in either profile: a restart stops running jobs.

```bash
sudo systemctl restart skreetos@personal.service skreetos@work.service
sleep 20
systemctl is-enabled skreetos@{personal,work}.service
systemctl is-active skreetos@{personal,work}.service
systemctl show skreetos@{personal,work}.service -p User -p MainPID -p NRestarts
sudo ss -ltnp '( sport = :8377 or sport = :8378 )'
```

**Expect:** `enabled` twice and `active` twice. Users `skreetos-personal` and `skreetos-work` with different nonzero
PIDs. `NRestarts=0`, or at least a count that stays the same when you run the `show` line again a minute later. Listeners
on `127.0.0.1:8377` and `127.0.0.1:8378`, plus `100.68.117.83:8377/8378` once Tailscale is up. Nothing on `0.0.0.0` or
`*`.

How the update supervisor works: it runs the build from 1.8. If
`/home/skreetos-<profile>/.local/share/skreetos-hub/main-releases/current` exists, the worker it starts is that
**main** release, not the wave-1 build. Check with
`sudo -u skreetos-personal cat /home/skreetos-personal/.local/share/skreetos-hub/main-releases/current 2>/dev/null || echo "no main release"`.

Clean up the transfer copies once both hubs are healthy:

```bash
sudo rm -f /home/skreetos-personal/skreetos-wave-1.bundle /home/skreetos-work/skreetos-wave-1.bundle
rm -f ~/skreetos-wave-1.bundle
```

---

## Part 2: MagicDNS re-check

The phone pairs Work at the full MagicDNS name, so this name must resolve on the Deck (and on the phone).

### 2.1 Inspect

```bash
tailscale status --self --peers=false
tailscale status --json | grep -E '"(MagicDNSSuffix|DNSName)"' | head -3
tailscale dns status 2>/dev/null | head -20
systemctl is-active systemd-resolved NetworkManager
ls -l /etc/resolv.conf
resolvectl status
NetworkManager --print-config 2>/dev/null | grep -E '^\s*(dns|rc-manager)\s*='
grep -rsE '^\s*(dns|rc-manager)\s*=' /etc/NetworkManager/NetworkManager.conf /etc/NetworkManager/conf.d/
```

**Healthy looks like:**

- `tailscale status` shows `100.68.117.83 steamdeck …`. `MagicDNSSuffix` is `tail193728.ts.net` and `DNSName` is
  `steamdeck.tail193728.ts.net.`
- `systemd-resolved` and `NetworkManager` both print `active`.
- `/etc/resolv.conf -> /run/systemd/resolve/stub-resolv.conf`. Other targets show the conflict that the fix below
  addresses, such as a regular file, `/run/NetworkManager/resolv.conf` or `/run/systemd/resolve/resolv.conf`.
- In `resolvectl status`, the `tailscale0` link lists `DNS Servers: 100.100.100.100` and a `DNS Domain` containing
  `tail193728.ts.net`. If "Override DNS servers" is on in the admin console, `~.` is listed too.
- NetworkManager's DNS mode is `dns=systemd-resolved`, or `dns=default` with resolv.conf pointing at the stub.
  `dns=none` or `rc-manager=unmanaged` combined with a regular `/etc/resolv.conf` means nobody hands the tailnet domain
  to the resolver.

### 2.2 Fix (only if 2.1 isn't healthy)

From https://tailscale.com/s/resolved-nm: point `/etc/resolv.conf` at the systemd-resolved stub, so NetworkManager uses
systemd-resolved and stops writing resolv.conf itself. Then restart resolved, NetworkManager and tailscaled. The extra
drop-in makes NetworkManager's mode explicit (that part isn't from the Tailscale page). `/etc` is writable on SteamOS 3 and
kept across updates, but recheck this after a SteamOS update.

```bash
sudo cp -a /etc/resolv.conf ~/resolv.conf.before-tailscale-fix 2>/dev/null || true
sudo systemctl enable --now systemd-resolved
printf '[main]\ndns=systemd-resolved\n' | sudo tee /etc/NetworkManager/conf.d/90-skreetos-dns.conf >/dev/null
sudo ln -sf /run/systemd/resolve/stub-resolv.conf /etc/resolv.conf
sudo systemctl restart systemd-resolved
sudo systemctl restart NetworkManager
sudo systemctl restart tailscaled
```

Wait about 15 seconds, then repeat 2.1. To undo: `sudo rm /etc/NetworkManager/conf.d/90-skreetos-dns.conf`, then
`sudo cp -a ~/resolv.conf.before-tailscale-fix /etc/resolv.conf`, and restart the same three services.

If `resolvectl status` shows another link with a DHCP `DNS Domain` and bare peer names go to the router, that's the
"Override DNS servers" case on the same page. Use full `*.tail193728.ts.net` names, or run
`sudo nmcli connection modify "<connection>" ipv4.ignore-auto-dns yes` and `sudo nmcli connection up "<connection>"`.
`<connection>` is the Wi-Fi name from `nmcli connection show`.

### 2.3 Confirm

```bash
ping -c 3 steamdeck.tail193728.ts.net
resolvectl query steamdeck.tail193728.ts.net
tailscale status            # pick a peer name from the second column, e.g. your PC or phone
resolvectl query PEER.tail193728.ts.net
getent hosts PEER
```

Replace `PEER` with that peer's name.

**Expect:** ping resolves to `100.68.117.83` with replies. Both `resolvectl query` lines answer from `tailscale0` with
`100.x.y.z` addresses matching `tailscale status`. `getent hosts PEER` (short name) returns the same address. A
`resolve call failed` or `Name or service not known` means 2.1 is still unhealthy.

---

## Part 3: GitHub credentials for hub updates from main

`Guppy-buh/SkreetOs` is **private**, so each hub's update supervisor needs a read-only token. Use a separate one per
profile. In this runbook they're called **GITHUB_TOKEN_PERSONAL** and **GITHUB_TOKEN_WORK**. Those are labels only:
neither is ever stored under that name, in a repo, or in shell history.

How the hub reads it: at startup (`src/MainUpdates.cs`, `TakeCredential`) it takes `SKREETOS_GITHUB_TOKEN` from the
environment. If that isn't set, it reads the systemd credential **`skreetos-github-token`** from
`$CREDENTIALS_DIRECTORY`. It then removes both variables from its environment, so agents and builds it starts don't see
them. The token is only handed to the `git ls-remote`/`git fetch` of `refs/heads/main`, as an HTTP header via
`--config-env`, never on a command line.

**Until `main` contains `linux/app/HubUpdates.cs`, the hub never updates.** Right now `main` has no `linux/` folder, so
the supervisor finds nothing to build and keeps running the wave-1 build. The tokens can still be set up now.

### 3.1 Create the two tokens (GitHub website, on any device)

Do this twice, once for GITHUB_TOKEN_PERSONAL and once for GITHUB_TOKEN_WORK:

1. GitHub → Settings → Developer settings → Personal access tokens → **Fine-grained tokens** → Generate new token.
2. Name: `SkreetOs hub personal` (or `… work`). Pick an expiration and note the date: when it expires, updates stop
   silently.
3. Resource owner: `Guppy-buh`. Repository access: **Only select repositories → SkreetOs**.
4. Repository permissions: **Contents: Read-only**. Metadata: Read-only is added automatically. Nothing else.
5. Generate it, and leave the page open for 3.3. Don't save it in a file or a notes app, and don't send it in a chat.

### 3.2 Check the Deck supports encrypted credentials

```bash
systemctl --version | head -1
git --version
command -v systemd-creds
```

**Expect:** systemd **250 or later**, Git 2.31 or later, and a path to `systemd-creds`. If systemd is older than 250, use
3.5 instead of 3.3.

### 3.3 Store each token as an encrypted systemd credential

Run this once with `p=personal`, then again with `p=work`. It asks for the token with a hidden prompt: paste it and press
Enter. The token goes straight from that prompt to `systemd-creds` on stdin, never onto a command line.

```bash
sudo -v
sudo systemd-creds setup
sudo install -d -m 700 -o root -g root /etc/credstore.encrypted
p=personal
(
  set -eu
  IFS= read -rsp "Paste GITHUB_TOKEN_${p^^}, then Enter: " t; echo
  printf '%s' "$t" | sudo systemd-creds encrypt --with-key=host --name=skreetos-github-token - \
    "/etc/credstore.encrypted/skreetos-$p-github-token.cred"
  unset t
)
sudo chmod 600 "/etc/credstore.encrypted/skreetos-$p-github-token.cred"
sudo install -d -m 755 "/etc/systemd/system/skreetos@$p.service.d"
printf '[Service]\nLoadCredentialEncrypted=skreetos-github-token:/etc/credstore.encrypted/skreetos-%s-github-token.cred\n' "$p" |
  sudo tee "/etc/systemd/system/skreetos@$p.service.d/github-token.conf" >/dev/null
sudo chmod 600 "/etc/systemd/system/skreetos@$p.service.d/github-token.conf"
sudo ls -l "/etc/credstore.encrypted/skreetos-$p-github-token.cred" "/etc/systemd/system/skreetos@$p.service.d/github-token.conf"
```

Then set `p=work` and run everything from the `(` line down again, pasting GITHUB_TOKEN_WORK.

**Expect:** `systemd-creds setup` is quiet or says the host key already exists. Both `ls -l` lines show
`-rw------- 1 root root`. `--with-key=host` ties the credential to this Deck's `/var/lib/systemd/credential.secret`
rather than the TPM, so firmware updates don't lock it out. Copying the `.cred` file to another machine gives nothing
usable.

Close the GitHub token page once both are stored. Clear the clipboard by copying something else.

### 3.4 Load and test

```bash
sudo systemctl daemon-reload
systemctl cat skreetos@personal.service | grep -A1 github-token.conf
for p in personal work; do
  sudo systemd-run --quiet --wait --pipe --collect -p User=skreetos-$p -p PrivateTmp=yes \
    -p LoadCredentialEncrypted=skreetos-github-token:/etc/credstore.encrypted/skreetos-$p-github-token.cred \
    /bin/bash -c 'export HOME=/tmp GIT_TERMINAL_PROMPT=0 GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null
      export GIT_AUTH="Authorization: Basic $(printf "x-access-token:%s" "$(cat "$CREDENTIALS_DIRECTORY/skreetos-github-token")" | base64 -w0)"
      git -c credential.helper= --config-env=http.extraHeader=GIT_AUTH ls-remote --refs https://github.com/Guppy-buh/SkreetOs.git refs/heads/main' \
    && echo "$p token works"
done
```

**Expect:** for each profile, one line `<40 hex characters>	refs/heads/main` followed by `personal token works` /
`work token works`. `Repository not found` or `Authentication failed` means the token's repository or permission is
wrong, or it expired. Make a new one and redo 3.3 for that profile.

Then restart the hubs (no agents working) so the services pick up the credential:

```bash
sudo systemctl restart skreetos@personal.service skreetos@work.service
sleep 20
systemctl is-active skreetos@{personal,work}.service
sudo ls -l /run/credentials/skreetos@personal.service/ /run/credentials/skreetos@work.service/
```

**Expect:** `active` twice, and a `skreetos-github-token` file in each directory. Don't `cat` it. Service output is
discarded on purpose, so once `main` contains the Linux hub, the sign that updates work is a new
`main-releases/<commit>` folder and a `current` file in the user's `~/.local/share/skreetos-hub`, within about
5 minutes of an idle hub and a newer main.

### 3.5 Fallbacks (only if 3.3 isn't possible)

- **systemd 247–249:** keep the token in a root-only file and use `LoadCredential=` (not encrypted at rest):

  ```bash
  p=personal
  sudo install -d -m 700 -o root -g root /etc/credstore
  ( set -eu; IFS= read -rsp "Paste GITHUB_TOKEN_${p^^}, then Enter: " t; echo
    printf '%s' "$t" | sudo install -m 600 -o root -g root /dev/stdin "/etc/credstore/skreetos-$p-github-token"; unset t )
  sudo install -d -m 755 "/etc/systemd/system/skreetos@$p.service.d"
  printf '[Service]\nLoadCredential=skreetos-github-token:/etc/credstore/skreetos-%s-github-token\n' "$p" |
    sudo tee "/etc/systemd/system/skreetos@$p.service.d/github-token.conf" >/dev/null
  sudo chmod 600 "/etc/systemd/system/skreetos@$p.service.d/github-token.conf"
  ```

  Then do the same for `p=work`, and run 3.4 with `-p LoadCredential=skreetos-github-token:/etc/credstore/skreetos-$p-github-token`
  in the test.
- **No credentials support at all:** use a root-only `EnvironmentFile=` holding `SKREETOS_GITHUB_TOKEN=…` (mode 600,
  root) in the same drop-in directory. **Never** use `Environment=SKREETOS_GITHUB_TOKEN=…`: any local user can read that
  with `systemctl show`.

### 3.6 Rotating or removing a token

To rotate, make a new token on GitHub and redo 3.3 for that profile (it overwrites the `.cred` file). Then
`sudo systemctl daemon-reload` and restart that one service, and delete the old token on GitHub. To remove, delete the
drop-in and the `.cred` file, then daemon-reload and restart.

---

## Part 4 (last): hands-on checks: CLI sign-in and pairing

These follow docs/LINUX.md "Always-on Steam Machine hub", with `~/Projects/SkreetOs` in place of `~/skr023-source`.

### 4.1 Sign in the CLIs for Personal

```bash
sudo -iu skreetos-personal
whoami; echo "$HOME"          # expect skreetos-personal and /home/skreetos-personal
```

Install only the CLIs you want (docs/LINUX.md step 5), then run each one and use its own interactive sign-in with your
**Personal** accounts:

```bash
curl -fsSL https://claude.ai/install.sh | bash      # then: claude
# npm install -g @openai/codex                      # then: codex   (needs Node.js via nvm)
# npm install -g @google/gemini-cli                 # then: gemini
bash ~/SkreetOs/run-linux.sh --check
exit
```

**Expect:** `--check` lists the CLIs you installed as found. Never paste keys into commands and never copy login folders
from another account or machine.

### 4.2 Sign in the CLIs for Work (set the three folders first)

```bash
sudo -iu skreetos-work
whoami; echo "$HOME"          # expect skreetos-work and /home/skreetos-work
acc="$HOME/.local/share/skreetos-hub/accounts"
mkdir -p -m 700 "$acc/claude" "$acc/codex" "$acc/gemini"
export CLAUDE_CONFIG_DIR="$acc/claude" CODEX_HOME="$acc/codex" GEMINI_CLI_HOME="$acc/gemini"
env | grep -E '^(CLAUDE_CONFIG_DIR|CODEX_HOME|GEMINI_CLI_HOME)='
```

**Expect:** all three variables printed, pointing under `/home/skreetos-work/.local/share/skreetos-hub/accounts`. Only
then install and sign in to each CLI **in this same shell** with your **Work** accounts, run
`bash ~/SkreetOs/run-linux.sh --check`, and `exit`. If you open a new shell, set the three variables again before running
any CLI. Stop if you're unsure which account is active.

Clone projects separately under each user's `~/projects` with Git. That's the default phone task folder.

### 4.3 Pair the phone: Personal first

From the desktop account:

```bash
pair_hub() {
  case "${1:-}" in personal|work) ;; *) echo "Choose personal or work"; return 2 ;; esac
  local u="skreetos-$1"
  sudo -u "$u" env -i HOME="/home/$u" XDG_RUNTIME_DIR="/run/$u" PATH=/usr/bin:/bin \
    "/home/$u/SkreetOs/linux/dist/skreetos" --hub "$1" --pair
}
pair_hub personal
```

**Expect:** `personal: ` followed by an address on `100.68.117.83:8377` and a one-time code. If it says
`Cannot reach the personal hub`, recheck 1.9 and that `/run/skreetos-personal` is mode 700
(`sudo stat -c '%a %U %n' /run/skreetos-personal /run/skreetos-work`).

1. On the phone, turn Wi-Fi **off** and Tailscale **on**. Open the Personal address, enter the code there only, and bookmark
   it as Personal. Create an unlaunched task named `Personal-only`. Never save or share codes.

### 4.4 Pair Work

```bash
pair_hub work
```

2. In the same phone browser, open a second tab at **`http://steamdeck.tail193728.ts.net:8378`** (the full MagicDNS
   name, so the browser keeps separate cookies per host. If it doesn't resolve on the phone, fix MagicDNS first, as in Part 2).
   Check that it asks for a code **before** you enter the Work code. Bookmark it as Work. Expect no `Personal-only` task.
   Create `Work-only`, reload both tabs, and check each sees only its own task.
3. If your browser can delete one site's data, clear only `steamdeck.tail193728.ts.net`. Reload both: Work must ask for
   pairing again and Personal must stay signed in. Pair Work again. Otherwise skip this.
4. With CLIs signed in, launch a harmless task in each profile that only asks for the output of `whoami` and `pwd`.
   **Expect:** `skreetos-personal` with `/home/skreetos-personal/projects/…` and `skreetos-work` with
   `/home/skreetos-work/projects/…`. Chats, history and settings must stay separate. Stop testing if anything crosses.

### 4.5 Survives Gaming Mode, reboot and network loss

5. Close Konsole and return to Gaming Mode. Reload both tabs and send a follow-up in each.
6. With no jobs active, reboot normally. Before opening Desktop Mode, reload both bookmarks: tasks and sign-ins must have
   survived. Repeat after the next SteamOS update. If either is unavailable, recheck the users,
   `systemctl is-enabled skreetos@{personal,work}`, the drop-ins from Part 3 and Part 2's resolv.conf link.
7. Disconnect Tailscale on the phone with Wi-Fi still off. Both pages must be unable to load live data. Reconnect and confirm
   both recover.
8. Leave the Deck powered and awake, including in Gaming Mode. A sleeping Deck can't serve the phone (check the power
   settings so it doesn't suspend on AC power).

---

## Risks and things to watch

- **No updates from main yet:** `main` doesn't contain `linux/` (and so no `HubUpdates.cs`). Hub updates do nothing
  until `integration/wave-1` is merged into main. Once it is, anyone who can push to main can run build code as each hub
  user. Protect main.
- **Token expiry fails silently:** service output is discarded. Put the token expiry dates in a calendar.
- **Same-user exposure:** agents run as the same Linux user as their hub. The token is removed from the hub's
  environment and `CREDENTIALS_DIRECTORY` before agents start, but an agent determined to find it as that user could
  still read `/run/credentials/skreetos@<profile>.service/`. That's why the tokens are read-only, limited to one
  repository, and separate per profile.
- **~/skreetos-hub-setup.sh isn't in the repo:** read what it does (1.7) before running it again, so it doesn't refuse or
  re-create the existing users.
- **Restarts interrupt jobs:** 1.9 and 3.4 restart both hubs.
- **SteamOS updates** can reset `/etc` changes in rare cases. After one, recheck 2.1, the Part 3 drop-ins and the unit.
- **Untested on real hardware:** this runbook was written on Windows. If any output differs from **Expect**, stop and
  record it.
