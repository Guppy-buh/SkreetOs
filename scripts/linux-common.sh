# shellcheck shell=bash
# Shared by setup-linux.sh and run-linux.sh, which set $root (the SkreetOs folder) and source this file.

# The dotnet command of a .NET 10 (or newer) SDK: on PATH, or where dotnet-install.sh puts it for one person.
find_dotnet() {
  local candidate sdks
  for candidate in "$(command -v dotnet || true)" "${DOTNET_ROOT:-$HOME/.dotnet}/dotnet" "$HOME/.dotnet/dotnet"; do
    [[ -n $candidate && -x $candidate ]] || continue
    sdks=$("$candidate" --list-sdks 2>/dev/null) || continue
    if grep -qE '^[1-9][0-9]+\.' <<<"$sdks"; then
      printf '%s\n' "$candidate"
      return 0
    fi
  done
  return 1
}

# Runs dotnet with settings meant for builds only, so SkreetOs and its agents don't inherit them.
# (Invariant globalization: the SDK works without the ICU libraries.)
run_dotnet() {
  local dotnet=$1
  shift
  DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 "$dotnet" "$@"
}

# .NET's name for this computer.
runtime_id() {
  case "$(uname -m)" in
    x86_64 | amd64) echo linux-x64 ;;
    aarch64 | arm64) echo linux-arm64 ;;
    *) echo "SkreetOs needs a 64-bit x86 or ARM processor; this one is $(uname -m)." >&2; return 1 ;;
  esac
}

require_linux() {
  if [[ $(uname -s) != Linux ]]; then
    echo "This script is for Linux. On Windows, use build.ps1 and \"Open SkreetOs.cmd\"." >&2
    exit 1
  fi
  if [[ $(id -u) -eq 0 ]]; then
    echo "Run this as yourself, not with sudo: SkreetOs lives in your home folder." >&2
    exit 1
  fi
}
