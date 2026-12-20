#!/usr/bin/env bash
# Makes dist-portable/SkreetOs: SkreetOs's editable source, to copy to a flash drive and set up on a Linux computer
# (docs/LINUX.md). The same as make-portable.ps1, for Linux and Git Bash. No build output, git history, settings or
# sign-ins go in; a file that looks like it holds a secret stops it.
set -euo pipefail

root=$(cd -P "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)
out="$root/dist-portable/SkreetOs"
cd "$root"

# Keep these three in step with make-portable.ps1.
skip_dirs='^App/|(^|/)(\.git|\.vs|\.claude|node_modules|bin|obj|dist|dist\.new|dist\.old|dist-portable)/'
secret_names='(^|/)(\.env(\..*)?|\.npmrc|\.netrc|\.git-credentials|\.?credentials(\.json)?|auth\.json|oauth_creds\.json|secrets?\.(json|ya?ml|toml|txt)|id_(rsa|dsa|ecdsa|ed25519)[^/]*|settings\.local\.json|[^/]*\.(pem|key|pfx|p12|kdbx|db|sqlite3?|user))$'
secret_text='sk-ant-[A-Za-z0-9_-]{16,}|sk-(proj-)?[A-Za-z0-9_-]{32,}|gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{30,}|AIza[0-9A-Za-z_-]{35}|AKIA[0-9A-Z]{16}|xox[baprs]-[A-Za-z0-9-]{10,}|-----BEGIN [A-Z ]*PRIVATE KEY-----'
made_up='^tests/(ContextTests|SecretTests)\.cs$'   # these test the secret filter with made-up keys

# What git knows plus new files it doesn't ignore; in a copy without git, every file.
if [[ -e .git ]] && command -v git >/dev/null; then
  list=$(git -c core.quotePath=false ls-files --cached --others --exclude-standard)
else
  list=$(find . \( -name .git -o -name node_modules -o -name bin -o -name obj -o -name dist -o -name dist-portable \) -prune -o -type f -print | sed 's|^\./||')
fi

files=()
left_out=()
while IFS= read -r file; do
  [[ -f $file && ! -L $file ]] || continue   # deleted but not committed, or a link
  if [[ $file =~ $skip_dirs ]]; then continue; fi
  if grep -qiE "$secret_names" <<<"$file"; then left_out+=("$file"); continue; fi
  files+=("$file")
done < <(LC_ALL=C sort -u <<<"$list")

found=$(for file in "${files[@]}"; do
  if [[ ! $file =~ $made_up ]] && grep -qIE -e "$secret_text" "$file"; then printf '  %s\n' "$file"; fi
done)
if [[ -n $found ]]; then
  printf 'Stopped: these files look like they hold a key or token. Nothing was copied.\n%s\n' "$found" >&2
  exit 1
fi

if [[ -L $root/dist-portable || -L $out ]]; then echo "dist-portable is a link; remove it first." >&2; exit 1; fi
rm -rf "$out"
for file in "${files[@]}"; do
  mkdir -p "$out/$(dirname "$file")"
  if [[ $file == *.sh ]]; then
    tr -d '\r' <"$file" >"$out/$file"
    chmod +x "$out/$file"
  else
    cp "$file" "$out/$file"
  fi
done

for needed in setup-linux.sh run-linux.sh docs/LINUX.md linux/app/packages.lock.json; do
  if [[ ! -f $out/$needed ]]; then echo "The bundle is incomplete: $needed is missing." >&2; exit 1; fi
done
if ((${#left_out[@]})); then printf 'Left out, because of its name: %s\n' "${left_out[@]}"; fi
echo "Made $out: ${#files[@]} files, $(du -sh "$out" | cut -f1)."
echo "Copy that folder to the flash drive. On the Steam Machine: copy it to your home folder, then bash setup-linux.sh (docs/LINUX.md)."
