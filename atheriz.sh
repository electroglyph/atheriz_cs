#!/usr/bin/env bash
# Port of atheriz = "atheriz.atheriz:main" (pyproject.toml:99) — C# analogue
# Mirrors atheriz/atheriz.py:1559 CLI: start|stop|restart|reload|reset|create|new|test
# Usage: ./atheriz.sh [--help] [start|new|create|...]
# Run ./build.sh to prebuild the engine and webclient.
# A sourced launcher can change the caller's directory after `new`.
# An interactive child opens a shell in the created game instead.
__atheriz_land_in_new_game() {
  # $1 is the `new` verb. Resolves its folder into $__atheriz_landed_dir
  # (empty when absent) and cds there when it exists. The cd is real for
  # the sourced parent; for an executed child it just stages the subshell
  # below (a child cwd dies with it, so it never moves the operator).
  # Flags and flag values are skipped; the first bare token wins.
  shift
  __atheriz_landed_dir=""
  local __atheriz_a __atheriz_skip="" __atheriz_literal=0
  for __atheriz_a in "$@"; do
    if [ "$__atheriz_skip" = value ]; then __atheriz_skip=""; continue; fi
    if [ "$__atheriz_skip" = bool ]; then
      __atheriz_skip=""
      case "$__atheriz_a" in [Tt][Rr][Uu][Ee]|[Ff][Aa][Ll][Ss][Ee]) continue ;; esac
    fi
    if [ "$__atheriz_literal" = 0 ]; then
      case "$__atheriz_a" in
        --help|-h|'-?'|'/h'|'/?') __atheriz_landed_dir=""; return ;;
        --) __atheriz_literal=1; continue ;;
        --port|-p|--host|--telnet-port) __atheriz_skip=value; continue ;;
        --overwrite|--force|--foreground|-f) __atheriz_skip=bool; continue ;;
        -*) continue ;;
      esac
    fi
    if [ -z "$__atheriz_landed_dir" ]; then __atheriz_landed_dir="$__atheriz_a"; fi
  done
  local CDPATH=''
  if [ -z "$__atheriz_landed_dir" ] || ! cd -- "$__atheriz_landed_dir" 2>/dev/null; then
    __atheriz_landed_dir=""
  fi
}
__atheriz_new_shell() {
  # Prints the path of an interactive shell for the `new` subshell: the
  # parent shell's own binary first (same shell back), then $SHELL.
  # Empty when nothing usable is found.
  __atheriz_pcomm=""
  if [ -r "/proc/$PPID/exe" ]; then
    __atheriz_pcomm="$(readlink "/proc/$PPID/exe" 2>/dev/null || true)"
  fi
  if [ -z "$__atheriz_pcomm" ] && command -v ps >/dev/null 2>&1; then
    __atheriz_pcomm="$(ps -p "$PPID" -o comm= 2>/dev/null | tr -d '[:space:]' || true)"
  fi
  case "$__atheriz_pcomm" in
    *fish) echo fish ;;
    *bash) echo bash ;;
    *zsh) echo zsh ;;
    *)
      if [ -n "${SHELL:-}" ] && command -v "$SHELL" >/dev/null 2>&1; then echo "$SHELL"; fi
      ;;
  esac
  unset __atheriz_pcomm || true
}
if [ -n "${BASH_SOURCE:-}" ] && [ "${BASH_SOURCE[0]}" != "$0" ]; then
  __atheriz_me="${BASH_SOURCE[0]}"
  __atheriz_sh=bash
elif [ -n "${ZSH_VERSION:-}" ]; then
  __atheriz_me="$(eval 'print -r -- ${(%):-%x}')"
  __atheriz_sh=bash
  case "${ZSH_EVAL_CONTEXT:-}" in *:file) ;; *) __atheriz_me="" ;; esac
else
  __atheriz_me=""
  __atheriz_sh=bash
fi
if [ -n "${__atheriz_me:-}" ] && [ -f "$__atheriz_me" ]; then
  ATHERIZ_SOURCED_CHILD=1 "$__atheriz_sh" "$__atheriz_me" "$@"
  __atheriz_src_rc=$?
  if [ $__atheriz_src_rc -eq 0 ] && [ "${1:-}" = "new" ]; then
    __atheriz_land_in_new_game "$@"
  fi
  unset __atheriz_me __atheriz_sh __atheriz_landed_dir || true
  return $__atheriz_src_rc
fi
unset __atheriz_me __atheriz_sh __atheriz_src_rc __atheriz_landed_dir 2>/dev/null || true
set -euo pipefail

SCRIPT_DIR="$(CDPATH= cd -- "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJECT_ROOT="$SCRIPT_DIR"
SERVER_PROJ="$PROJECT_ROOT/src/Atheriz.Server/Atheriz.Server.csproj"
SERVER_DLL_DEBUG="$PROJECT_ROOT/src/Atheriz.Server/bin/Debug/net11.0/Atheriz.Server.dll"
SERVER_DLL_RELEASE="$PROJECT_ROOT/src/Atheriz.Server/bin/Release/net11.0/Atheriz.Server.dll"
PUBLISH_DIR="$PROJECT_ROOT/publish"
PUBLISH_DLL="$PUBLISH_DIR/Atheriz.Server.dll"

if ! command -v dotnet >/dev/null 2>&1; then
  echo "error: dotnet SDK 11.0.100+ required (see global.json, dotnet --version)" >&2
  exit 1
fi

# Running the DLL keeps relative game paths rooted in the caller's directory.
for dll in "$SERVER_DLL_RELEASE" "$SERVER_DLL_DEBUG" "$PUBLISH_DLL"; do
  if [ -f "$dll" ]; then break; fi
done
if [ ! -f "$dll" ]; then
  dotnet build "$SERVER_PROJ" -c Release --nologo
  dll="$SERVER_DLL_RELEASE"
fi

# --- webclient staleness handling ---
# Two levels, mirroring the build/deploy pipeline:
#   L1: webclient/src newer than the staged server copy (wwwroot).
#       Start warns without blocking. New, restart, reset and reload
#       refresh the webclient through the server.
#   L2: this game's staged copy (CWD/web/static) differs from wwwroot
#       → dotnet <server.dll> deploy game --web-root "<game>/web"
# L2 compares the entry HTML files: they embed the hashed asset names, so any
# rebuild changes them.
WEBCLIENT_DIR="$PROJECT_ROOT/webclient"
WWWROOT="$PROJECT_ROOT/src/Atheriz.Server/wwwroot"
SRC_HASH_FILE="$WWWROOT/.webclient-hash"

web_src_stale() {
  [ -d "$WEBCLIENT_DIR/src" ] || return 1
  [ -f "$SRC_HASH_FILE" ] || return 0
  [ -f "$WWWROOT/webclient/index.html" ] || return 0
  [ -f "$WWWROOT/atheriz_draw/index.html" ] || return 0
  command -v node >/dev/null 2>&1 || return 1
  local current stored
  if ! current=$(node "$WEBCLIENT_DIR/hash-build-inputs.mjs" "$WEBCLIENT_DIR" 2>/dev/null); then
    return 0
  fi
  stored=$(tr -d '[:space:]' <"$SRC_HASH_FILE")
  [ -z "$current" ] || [ "$current" != "$stored" ]
}

check_staged_entry() {
  # $1 = game entry html, $2 = wwwroot reference html, $3 = label
  # 0 (stale/missing) when the game copy needs refreshing.
  local game="$1" ref="$2"
  [ -f "$ref" ] || return 1
  if [ ! -f "$game" ]; then
    [ -d "./web" ] || return 1
    echo "WARNING: this game has no staged $3 entry ($game missing)." >&2
    return 0
  fi
  if command -v cmp >/dev/null 2>&1 && ! cmp -s "$game" "$ref"; then
    echo "WARNING: this game's staged $3 differs from the server copy." >&2
    return 0
  fi
  return 1
}

check_webclient_sync() {
  # $1 = "game" to also compare this game's staged copy (CWD).
  if web_src_stale; then
    echo "WARNING: webclient sources are newer than the staged server copy." >&2
    echo "  Rebuild with: $PROJECT_ROOT/build.sh  (build.cmd on Windows)" >&2
  fi
  if [ "${1:-}" = "game" ]; then
    local game_assets_stale=0
    if check_staged_entry "./web/static/atheriz_draw/index.html" "$WWWROOT/atheriz_draw/index.html" "draw"; then
      game_assets_stale=1
    fi
    if check_staged_entry "./web/static/webclient/index.html" "$WWWROOT/webclient/index.html" "webclient"; then
      game_assets_stale=1
    fi
    if [ "$game_assets_stale" -eq 1 ]; then
      echo "  Refresh this game's copy with: dotnet \"$dll\" deploy game --web-root \"$(pwd)/web\"" >&2
    fi
  fi
  return 0
}

if [ $# -eq 0 ]; then set -- --help; fi
if [ "$1" = start ]; then check_webclient_sync game; fi
if [ "${1:-}" = "new" ]; then
  # `new` drops you in the created game on success: this child cannot move
  # your shell, so on an interactive terminal it execs a fresh shell rooted
  # there instead — `exit` takes you back to the shell you ran this from.
  # Non-tty runs (scripts, CI), test harnesses (ATHERIZ_NO_SUBSHELL), and
  # the sourced-child run just report the exit code.
  __atheriz_new_rc=0
  __atheriz_came_from="$PWD"
  dotnet "$dll" "$@" || __atheriz_new_rc=$?
  __atheriz_land_in_new_game "$@"
  if [ -n "$__atheriz_landed_dir" ] && [ -z "${ATHERIZ_SOURCED_CHILD:-}" ] && [ -z "${ATHERIZ_NO_SUBSHELL:-}" ] && [ -t 0 ] && [ "$__atheriz_new_rc" -eq 0 ]; then
    __atheriz_sh="$(__atheriz_new_shell)"
    if [ -n "$__atheriz_sh" ] && command -v "$__atheriz_sh" >/dev/null 2>&1; then
      echo "Entering a new $__atheriz_sh in $__atheriz_landed_dir (exit to return to $__atheriz_came_from)..."
      exec "$__atheriz_sh"
    fi
  fi
  exit $__atheriz_new_rc
fi
exec dotnet "$dll" "$@"
