#!/usr/bin/env bash
# Port of atheriz = "atheriz.atheriz:main" (pyproject.toml:99) — C# analogue
# Mirrors atheriz/atheriz.py:1559 CLI: start|stop|restart|reload|reset|create|new|test
# Usage: ./atheriz.sh [--help] [start|new|create|...]
# Engine requires webclient — run ./build.sh first on fresh clone
# `new` moves your shell into the created game on success — sourced
# (`source ./atheriz.sh new <folder>`, bash/zsh) or plain execution —
# except a plain executed .sh cannot move its parent (child-process
# boundary), so that one only prints the follow-up. Sourced invocations
# run the real command in a child, then land the same way.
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
  if [ -n "$__atheriz_landed_dir" ] && [ -d "$__atheriz_landed_dir" ]; then cd -- "$__atheriz_landed_dir" 2>/dev/null || true; fi
}
__atheriz_saw_foreground() {
  # True when `new` was asked to stay in-process: a Ctrl-C'd foreground
  # server exits nonzero, but its operator watched the outcome, so the
  # folder is still a good place to land.
  for __atheriz_f in "$@"; do
    case "$__atheriz_f" in
      --foreground|-f) return 0 ;;
    esac
  done
  return 1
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

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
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

# Prefer built DLL to preserve CWD (game folder) — dotnet run --project changes CWD to project dir
# See README.md Game-folder commands note
have_dll() {
  for dll in "$SERVER_DLL_RELEASE" "$SERVER_DLL_DEBUG" "$PUBLISH_DLL"; do
    if [ -f "$dll" ]; then
      return 0
    fi
  done
  return 1
}

run_via_dll() {
  for dll in "$SERVER_DLL_RELEASE" "$SERVER_DLL_DEBUG" "$PUBLISH_DLL"; do
    if [ -f "$dll" ]; then
      exec dotnet "$dll" "$@"
    fi
  done
  return 1
}

run_via_project() {
  exec dotnet run --project "$SERVER_PROJ" -- "$@"
}

# Runs the server command as a CHILD (never exec), returning its code.
# Used only for `new`, which must survive the child to cd into the
# created game afterwards. Every other verb keeps execing above/below.
run_child() {
  for dll in "$SERVER_DLL_RELEASE" "$SERVER_DLL_DEBUG" "$PUBLISH_DLL"; do
    if [ -f "$dll" ]; then
      dotnet "$dll" "$@" || return $?
      return 0
    fi
  done
  echo "note: no built Atheriz.Server.dll found — building via dotnet run --project (will be slower)" >&2
  echo "hint: run ./build.sh to pre-build webclient + engine" >&2
  dotnet run --project "$SERVER_PROJ" -- "$@" || return $?
  return 0
}

# --- webclient staleness handling ---
# Two levels, mirroring the build/deploy pipeline:
#   L1: webclient/src newer than the staged server copy (wwwroot).
#       Serve commands (start/restart/reload) warn only and never block
#       startup; scaffold commands (new/create) rebuild first via
#       ./build.sh, since scaffolding would otherwise bake the stale
#       stage into the new game folder.
#   L2: this game's staged copy (CWD/web/static) differs from wwwroot
#       → dotnet <server.dll> deploy game --web-root "<game>/web"
# L2 compares the entry HTML files: they embed the hashed asset names, so any
# rebuild changes them. Only runs for serve/scaffold commands.
WEBCLIENT_DIR="$PROJECT_ROOT/webclient"
WWWROOT="$PROJECT_ROOT/src/Atheriz.Server/wwwroot"
SRC_HASH_FILE="$WWWROOT/.webclient-hash"

web_src_stale() {
  # 0 (stale) when sources differ from the last staged build. Compares
  # the same content hash build.sh records (not mtimes, which copies and
  # checkouts can fake), so the two can never disagree about staleness.
  [ -d "$WEBCLIENT_DIR/src" ] || return 1
  [ -f "$SRC_HASH_FILE" ] || return 0
  [ -f "$WWWROOT/atheriz_draw/index.html" ] || return 0
  local current stored
  current=$(find "$WEBCLIENT_DIR/src" "$WEBCLIENT_DIR/fonts" "$WEBCLIENT_DIR/public" "$WEBCLIENT_DIR/index.html" "$WEBCLIENT_DIR/webclient/index.html" "$WEBCLIENT_DIR/vite.config.ts" "$WEBCLIENT_DIR/package.json" \
    "$WEBCLIENT_DIR/package-lock.json" "$WEBCLIENT_DIR/tsconfig.json" \
    -type f -print0 2>/dev/null | sort -z | xargs -0 sha256sum 2>/dev/null | sha256sum | cut -d' ' -f1)
  stored=$(tr -d '[:space:]' <"$SRC_HASH_FILE")
  # An unreadable hash is stale (rebuild, the safe direction); the legacy
  # trailing-space hash files compare clean after whitespace stripping.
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
  # $1 = "game" to also compare this game's staged copy (CWD); omit for
  # other serve commands. (new/create never call this — they rebuild when
  # stale instead of warning, and the game does not exist yet, so CWD may
  # incidentally be another game folder that must never be judged.)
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
      # Print a concrete runnable command: first built DLL wins, same
      # Release → Debug → publish order run_via_dll executes.
      for _dll in "$SERVER_DLL_RELEASE" "$SERVER_DLL_DEBUG" "$PUBLISH_DLL"; do
        if [ -f "$_dll" ]; then
          echo "  Refresh this game's copy with: dotnet \"$_dll\" deploy game --web-root \"$(pwd)/web\"" >&2
          break
        fi
      done
    fi
  fi
  return 0
}

if [ $# -eq 0 ]; then
  # No args → help (mirrors atheriz --help)
  if have_dll; then
    # DLL exists: run it directly so its stderr surfaces (no silent fallback)
    run_via_dll --help
    exit $?
  fi
  run_via_project --help
  exit $?
fi

# A built DLL exists → run it directly so server stderr surfaces.
# Fall back to dotnet-run only when nothing is built yet.
case "${1:-}" in
  start|restart|reload)
    check_webclient_sync game
    ;;
  new|create)
    # Scaffolding copies wwwroot into the new game folder: a stale stage
    # would bake old assets into the game, so rebuild first instead of
    # warning. A failed rebuild aborts (set -e) rather than scaffolding
    # from a stale copy.
    if web_src_stale; then
      echo "webclient sources are newer than the staged server copy — rebuilding first..." >&2
      "$PROJECT_ROOT/build.sh"
    fi
    ;;
esac
if [ "${1:-}" = "new" ]; then
  # `new` drops you in the created game on success: this child cannot move
  # your shell, so on an interactive terminal it execs a fresh shell rooted
  # there instead — `exit` takes you back to the shell you ran this from.
  # Non-tty runs (scripts, CI), test harnesses (ATHERIZ_NO_SUBSHELL), and
  # the sourced-child run just report the exit code.
  __atheriz_new_rc=0
  __atheriz_came_from="$PWD"
  run_child "$@" || __atheriz_new_rc=$?
  __atheriz_land_in_new_game "$@"
  if [ -n "$__atheriz_landed_dir" ] && [ -z "${ATHERIZ_SOURCED_CHILD:-}" ] && [ -z "${ATHERIZ_NO_SUBSHELL:-}" ] && [ -t 0 ] && { [ $__atheriz_new_rc -eq 0 ] || __atheriz_saw_foreground "$@"; }; then
    __atheriz_sh="$(__atheriz_new_shell)"
    if [ -n "$__atheriz_sh" ] && command -v "$__atheriz_sh" >/dev/null 2>&1; then
      echo "Entering a new $__atheriz_sh in $__atheriz_landed_dir (exit to return to $__atheriz_came_from)..."
      exec "$__atheriz_sh"
    fi
  fi
  exit $__atheriz_new_rc
fi
if have_dll; then
  run_via_dll "$@"
  exit $?
fi
echo "note: no built Atheriz.Server.dll found — building via dotnet run --project (will be slower)" >&2
echo "hint: run ./build.sh to pre-build webclient + engine" >&2
run_via_project "$@"
