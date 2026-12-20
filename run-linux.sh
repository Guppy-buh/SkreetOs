#!/usr/bin/env bash
# Starts SkreetOs on Linux, after building it when its source has changed. Works without the executable bit, which
# FAT32 and exFAT drives drop:  bash run-linux.sh
#
#   bash run-linux.sh              build if needed, then start (or open it again if it already runs)
#   bash run-linux.sh --build      build only
#   bash run-linux.sh --no-build   start the last good build, whatever the source looks like now
#   bash run-linux.sh --test       run the Linux checks
#   bash run-linux.sh --help       SkreetOs's own options (--folder, --port, --listen, --pair, --check, ...)
set -euo pipefail

root=$(cd -P "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)
# shellcheck source=scripts/linux-common.sh
source "$root/scripts/linux-common.sh"
dist="$root/linux/dist"

need_dotnet() {
  if ! dotnet=$(find_dotnet); then
    echo "The .NET 10 SDK was not found. Run: bash \"$root/setup-linux.sh\"" >&2
    exit 1
  fi
}

# One hash over every file a build uses. (Dates won't do: copying a folder can keep old ones.)
fingerprint() {
  (
    cd "$root"
    find src hook linux scripts/linux-common.sh run-linux.sh \
      \( -name bin -o -name obj -o -path linux/dist -o -path linux/dist.new -o -path linux/dist.old -o -path linux/tests \) -prune -o \
      -type f \( -name '*.cs' -o -name '*.csproj' -o -name 'packages.lock.json' -o -name '*.sh' -o -path 'src/Web/*' \) -print0 |
      LC_ALL=C sort -z | xargs -0 sha256sum | sha256sum | cut -d' ' -f1
  )
}

# Builds beside the last good build and swaps it in at the end, so a failed build leaves that one working and a running
# SkreetOs keeps the files it has open. The hook comes first: its SHA-256 is built into the app, which only lets Claude
# run a copy of the hook with exactly that hash (src/HookGuard.cs).
build() {
  local rid hash want new="$root/linux/dist.new" old="$root/linux/dist.old" hook="$root/linux/dist.new/hook"
  need_dotnet
  rid=$(runtime_id)
  want=$(fingerprint)
  echo "Building SkreetOs ($rid). The first build downloads packages and takes longer."
  rm -rf "$new"
  mkdir -p "$hook"
  run_dotnet "$dotnet" publish "$root/linux/hook/SkreetOs.Hook.Linux.csproj" -c Release -r "$rid" --self-contained -o "$hook" -nologo -v q || return 1
  hash=$(sha256sum "$hook/SkreetOs.Hook" | cut -d' ' -f1)
  run_dotnet "$dotnet" publish "$root/linux/app/SkreetOs.Linux.csproj" -c Release -r "$rid" --self-contained -o "$new" -nologo -v q "-p:HookSha256=$hash" || return 1
  cp "$hook/SkreetOs.Hook" "$new/SkreetOs.Hook" || return 1
  rm -rf "$hook"
  chmod +x "$new/skreetos" "$new/SkreetOs.Hook" || return 1
  printf '%s\n' "$want" >"$new/.source"
  rm -rf "$old"
  if [[ -e $dist ]]; then mv "$dist" "$old"; fi
  mv "$new" "$dist" || return 1
  rm -rf "$old"
  echo "Built into $dist. If SkreetOs is running, quit it and start it again to use this build."
}

build_or_explain() {
  if build; then return 0; fi
  rm -rf "$root/linux/dist.new"
  echo "The build failed; the errors are above." >&2
  if [[ -x $dist/skreetos ]]; then echo "The last good build still works: bash \"$root/run-linux.sh\" --no-build" >&2; fi
  exit 1
}

require_linux

case "${1:-}" in
  --menu)   # from the application menu: its terminal window closes with this script, so keep an error readable
    shift
    if ! bash "$root/run-linux.sh" "$@"; then read -r -p "Press Enter to close this window." || true; fi
    exit 0
    ;;
  --build)
    build_or_explain
    exit 0
    ;;
  --test)
    need_dotnet
    DOTNET_HOST_PATH="$dotnet" run_dotnet "$dotnet" run --project "$root/linux/tests"   # the tests start the hook with it
    exit
    ;;
  --no-build)
    shift
    ;;
  *)
    if [[ ! -x $dist/skreetos || $(cat "$dist/.source" 2>/dev/null) != "$(fingerprint)" ]]; then build_or_explain; fi
    ;;
esac

if [[ ! -x $dist/skreetos ]]; then
  echo "There is no runnable build in $dist. Run: bash \"$root/run-linux.sh\" --build" >&2
  echo "If that folder is on a flash drive, copy SkreetOs to your home folder first." >&2
  exit 1
fi
exec "$dist/skreetos" "$@"
