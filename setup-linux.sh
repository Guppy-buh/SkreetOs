#!/usr/bin/env bash
# Sets SkreetOs up on Linux, made with SteamOS (Steam Machine, Steam Deck) in mind: checks what it needs, builds it and
# adds it to the application menu. Everything goes in your home folder; nothing needs sudo.
#
#   bash setup-linux.sh          asks before installing anything
#   bash setup-linux.sh --yes    installs the .NET SDK without asking, if it's missing
set -euo pipefail

root=$(cd -P "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)
# shellcheck source=scripts/linux-common.sh
source "$root/scripts/linux-common.sh"

yes=false
case "${1:-}" in
  '') ;;
  --yes) yes=true ;;
  *) echo "Usage: bash setup-linux.sh [--yes]" >&2; exit 2 ;;
esac
require_linux
runtime_id >/dev/null

say() { printf '\n== %s\n' "$1"; }

# ---------------- where it is ----------------
case "$(stat -f -c %T "$root" 2>/dev/null || echo unknown)" in
  msdos | vfat | exfat | fuseblk | ntfs* | iso9660)
    echo "SkreetOs is still on the flash drive ($root)." >&2
    echo "Copy it to your home folder and run setup there:" >&2
    echo "  cp -r \"$root\" ~/SkreetOs && bash ~/SkreetOs/setup-linux.sh" >&2
    exit 1
    ;;
esac
if [[ ! -w $root ]]; then echo "You can't write in $root. Copy SkreetOs to your home folder first." >&2; exit 1; fi
# Bash reads the scripts directly. Only the published binaries need execute permission.
probe=$(mktemp "$root/linux/.exec-test.XXXXXXXX") || {
  echo "Cannot write to $root/linux. Use a fresh checkout owned by $(id -un) under $HOME." >&2
  exit 1
}
trap 'rm -f "$probe"' EXIT
printf '#!/bin/sh\nexit 0\n' > "$probe"
if ! chmod 700 "$probe" || ! "$probe"; then
  echo "Cannot execute programs under $root/linux. Check findmnt -T '$root/linux' -no OPTIONS for noexec." >&2
  echo "Use a fresh checkout on an executable filesystem in your home folder. Do not run setup with sudo." >&2
  exit 1
fi
rm -f "$probe"
trap - EXIT

# ---------------- the system ----------------
# shellcheck source=/dev/null
system=$(. /etc/os-release 2>/dev/null && printf '%s' "${ID:-}" || true)
if [[ $system == steamos ]]; then
  say "SteamOS"
  cat <<'TEXT'
- Use Desktop Mode: Steam button > Power > Switch to Desktop. For Gaming Mode use the hub services in docs/LINUX.md.
- The system partition is read-only, and system updates replace what pacman put there. So don't turn that off for
  SkreetOs: the .NET SDK, Node.js and the agent CLIs all install into your home folder, which updates leave alone.
- If you'd rather have a normal pacman, use a Distrobox container and run SkreetOs and the CLIs inside it.
TEXT
fi

# ---------------- .NET: builds SkreetOs ----------------
say ".NET 10 SDK (needed)"
if ! dotnet=$(find_dotnet); then
  echo "Not found. Microsoft's installer can put it in ~/.dotnet (about 600 MB, no sudo)."
  if ! $yes; then
    answer=
    read -r -p "Install it now? [y/N] " answer || true
    if [[ ! $answer =~ ^[Yy] ]]; then
      echo "Then install it yourself (https://learn.microsoft.com/dotnet/core/install/linux-scripted-manual) and run this again."
      exit 1
    fi
  fi
  installer=$(mktemp)
  trap 'rm -f "$installer"' EXIT
  curl -fsSL --proto '=https' https://dot.net/v1/dotnet-install.sh -o "$installer"
  bash "$installer" --channel 10.0 --install-dir "$HOME/.dotnet"
  dotnet=$(find_dotnet) || { echo "The .NET SDK was installed but doesn't start. Try: ~/.dotnet/dotnet --info" >&2; exit 1; }
fi
echo "Found $dotnet ($(run_dotnet "$dotnet" --version))"

# ---------------- Node.js: only runs Codex and Gemini ----------------
say "Node.js and npm (only for the Codex and Gemini CLIs)"
node=$(command -v node || true)
if [[ -z $node ]]; then node=$(find "$HOME/.nvm/versions/node" -maxdepth 3 -path '*/bin/node' 2>/dev/null | sort -V | tail -n 1 || true); fi
if [[ -n $node ]]; then
  echo "Found $node ($("$node" --version))"
  if [[ ! -x $(dirname "$node")/npm ]] && ! command -v npm >/dev/null; then echo "npm was not found beside it; you need it to install those CLIs."; fi
else
  cat <<'TEXT'
Not found. Claude Code doesn't need it. For Codex or Gemini, install it into your home folder with nvm:
  1. Follow "Installing and Updating" on https://github.com/nvm-sh/nvm
  2. Open a new terminal and run: nvm install --lts
TEXT
fi

say "Git (for tasks in their own worktrees)"
command -v git || echo "Not found. SkreetOs works without it, but tasks can't have worktrees. A Distrobox container can provide it."

# ---------------- build ----------------
say "Build"
bash "$root/run-linux.sh" --build

# ---------------- application menu ----------------
say "Application menu"
# An Exec argument in double quotes: \ " ` and $ are escaped, then each \ again (the file's own rule), and % doubled.
quoted=$(printf '%s' "$root/run-linux.sh" | sed -e 's/[\\"`$]/\\&/g' -e 's/\\/\\\\/g' -e 's/%/%%/g')
plain=$(printf '%s' "$root" | sed -e 's/\\/\\\\/g')
menu="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
mkdir -p "$menu"
# Terminal=true: that window shows what SkreetOs is doing, and closing it quits SkreetOs.
cat >"$menu/skreetos.desktop" <<DESKTOP
[Desktop Entry]
Type=Application
Name=SkreetOs
Comment=Watch and drive AI coding agents
Exec=bash "$quoted" --menu
Path=$plain
Icon=$plain/src/Web/icon-512.png
Terminal=true
Categories=Development;
DESKTOP
if command -v update-desktop-database >/dev/null; then update-desktop-database "$menu" 2>/dev/null || true; fi
echo "Added $menu/skreetos.desktop"

# ---------------- agents ----------------
say "Agents"
# Exit 1 is normal before any CLI is installed. A launch failure must never say Ready.
"$root/linux/dist/skreetos" --check || {
  status=$?
  if (( status != 1 )); then
    echo "Could not run $root/linux/dist/skreetos (exit $status). Check file permissions and mount options." >&2
    exit "$status"
  fi
}
cat <<TEXT

Install the ones you want, then sign in to each of them yourself on this computer. No sign-in was copied with SkreetOs.
  Claude Code   curl -fsSL https://claude.ai/install.sh | bash    then run: claude
  Codex         npm install -g @openai/codex                      then run: codex
  Gemini        npm install -g @google/gemini-cli                 then run: gemini
  OpenCode      curl -fsSL https://opencode.ai/v2/install | bash     then run: opencode --standalone auth login

Ready. Start SkreetOs from the application menu (Development), or with:
  bash "$root/run-linux.sh"
TEXT
