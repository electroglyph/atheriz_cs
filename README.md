# AtheriZ — C# Port

(everything here is 100% clanker generated, but i've tried to do it as sanely as possible)

C# port of `atheriz` (Python MUD server) on **.NET 11** (C# 15, `net11.0`). Core engine is in `src/Atheriz.Core`, the server in `src/Atheriz.Server`, and game templates in `src/Atheriz.GameTemplate`. The webclient (terminal + drawing editor) is included — see the [changelog](CHANGELOG.md) and the [webclient changelog](webclient/CHANGELOG.md). User guides (install, game creation, commands, hosting, saves, plugins) live in [docs/](docs/README.md).

## Prereqs

- **.NET 11 SDK** (`11.0.100` or newer, see `global.json`):
  ```bash
  dotnet --version
  ```
- **Node 20.19+ / 22.12+** and **npm** — only needed to build the webclient (Vite 8 requires Node `^20.19.0 || >=22.12.0`):
  ```bash
  node --version
  npm --version
  ```

### Windows

**.NET 11 SDK** — either option (both install system-wide, run as admin):

- Installer: download the Windows x64 SDK from
  [dotnet.microsoft.com/en-us/download/dotnet/11.0](https://dotnet.microsoft.com/en-us/download/dotnet/11.0)
  and run it. Pick **x64** unless you know you need x86/Arm64.
- Or via winget:
  ```powershell
  winget install Microsoft.DotNet.SDK.11
  ```
  ([Microsoft Learn: Install .NET on Windows](https://learn.microsoft.com/en-us/dotnet/core/install/windows))

**Node.js 20.19+ / 22.12+** (npm is bundled with it): download the Windows LTS
installer from [nodejs.org/en/download](https://nodejs.org/en/download)
and run it, then verify with `node --version` / `npm --version`.

### Ubuntu

**.NET 11 SDK** ([Microsoft Learn: Install .NET on Ubuntu](https://learn.microsoft.com/en-us/dotnet/core/install/linux-ubuntu)):

```bash
sudo apt-get update && \
  sudo apt-get install -y dotnet-sdk-11.0
```

On Ubuntu 22.04 the SDK is not in the built-in feed — add the
backports PPA first:

```bash
sudo add-apt-repository ppa:dotnet/backports
```

(Ubuntu 24.04 and newer need no extra feed.)

**Node.js 20.19+ / 22.12+** — Ubuntu's stock `nodejs` package lags behind, so use
the NodeSource repo (npm ships with the `nodejs` package):

```bash
sudo apt install -y curl
curl -fsSL https://deb.nodesource.com/setup_lts.x -o nodesource_setup.sh
sudo -E bash nodesource_setup.sh
sudo apt install -y nodejs
node --version   # expect 20.19+ or 22.12+
```

### Arch

On Arch: `sudo pacman -S dotnet-sdk aspnet-targeting-pack nodejs npm`
(`aspnet-targeting-pack` is required: without it the `Atheriz.Server` web
project fails at restore with `NETSDK1226: Prune Package data not found`.)

## Build

From the repo root (where `Atheriz.sln` is):

```bash
./build.sh          # builds the webclient and the server
./build.sh --force  # rebuild webclient even if nothing changed
# Windows: build.cmd / build.cmd --force
```

The first run takes a bit (downloads webclient dependencies and copies fonts). The next run is fast if `webclient/src` hasn't changed.

You can also build with plain `dotnet`:

```bash
dotnet build Atheriz.sln -c Release
```

## Run

All commands work through the launch scripts:

```bash
./atheriz.sh --help
./atheriz.sh new /tmp/MyGame          # create a new game folder
./atheriz.sh new /tmp/MyGame --overwrite

# Windows: atheriz.cmd --help / atheriz.cmd new MyGame
```

That creates `MyGame.csproj` (+ `.Host.csproj`/`HostProgram.cs` typed host), `GameSettings.cs`, etc., plus `save/`, `secret/` and `web/` (with the webclient) — and its own `atheriz.sh` / `atheriz.cmd` launchers plus `build.sh` / `build.cmd` build scripts (see below).

For a non-interactive `new` (scripts, CI), pass the superuser credentials via the environment instead of the prompts:

```bash
ATHERIZ_SUPERUSER_USERNAME=admin ATHERIZ_SUPERUSER_PASSWORD=admin1234 ./atheriz.sh new /tmp/MyGame --overwrite
```

From inside your game folder — every new game gets its own `atheriz.sh` /
`atheriz.cmd`, so you never need to go back to the repo root (they forward
to the engine; override its location with `ATHERIZ_ROOT` if it moved):

```bash
cd /tmp/MyGame
./atheriz.sh create myaccount MyChar s3cretPass
./atheriz.sh start --foreground                 # runs on 0.0.0.0:9999 (web) + 0.0.0.0:4444 (telnet)
./atheriz.sh start --foreground --port 9999 --host 0.0.0.0
./atheriz.sh stop --port 9999
./atheriz.sh reload
./atheriz.sh reset          # always prompts [y/N]; no --yes flag — pipe `y` for scripts
# Windows: atheriz.cmd create ... / atheriz.cmd start --foreground
```

## Build a game

Game folders also get their own `build.sh` / `build.cmd`. From inside the game folder:

```bash
./build.sh               # rebuild the game plugin (Release) + redeploy the webclient into the game
./build.sh --no-web      # plugin only
./build.sh --web         # webclient redeploy only
./build.sh --reload      # build, then ask the running server to check (any combo: e.g. --no-web --reload)
# Windows: build.cmd [--no-web] [--web] [--reload]
```

The game build is what `reload` checks (the server rebuilds stale game-host projects itself before answering; a failed build aborts with the old logic untouched, a changed build answers restart-required). The web step is equivalent to running this from the repo root:

```bash
dotnet src/Atheriz.Server/bin/Release/net11.0/Atheriz.Server.dll deploy game --web-root "/tmp/MyGame/web"
```

If you prefer `dotnet` directly:

```bash
dotnet run --project src/Atheriz.Server -- --help
# game-folder commands need to keep your current directory as the game folder,
# so use the built dll:
dotnet build src/Atheriz.Server -c Release
dotnet src/Atheriz.Server/bin/Release/net11.0/Atheriz.Server.dll create myaccount MyChar pass
```

The server also supports `restart` and `test` (`test [args...]` forwards to `dotnet test`; a leading `core` argument is stripped for compatibility).

`/health` is liveness; `/ready` reports whether startup completed. Neither answers while the server is still starting — the HTTP listener is mapped only after `DoStartup` finishes, so a starting server refuses connections until then.

## Test

From the repo root:

```bash
dotnet test Atheriz.sln -c Release              # full suite (~5,000 tests; required after server changes)
dotnet test tests/Atheriz.Core.Tests/Atheriz.Core.Tests.csproj -c Release --filter FullyQualifiedName~PortedAccountTests
```

During iteration, use `--filter` for focused tests; run the full suite once at the end.

## Configuration

Ports and paths are in `src/Atheriz.Server/appsettings.json` (`Atheriz:` section). Defaults: `save` / `secret` in the game folder, `ServerName AtheriZ`, web `0.0.0.0:9999`, telnet `0.0.0.0:4444`. The telnet server (via `telnet_cs`) sends `DO TTYPE` on connect, then `WILL SGA` / `WILL BINARY` / `DO NAWS` once negotiation advances; charset negotiation stays off and text is UTF-8 both ways.

You can override with `appsettings.Development.json` or `ATHERIZ_` environment variables (e.g. `ATHERIZ_SSL_CERTFILE` for TLS, `ATHERIZ_SUPERUSER_USERNAME` / `ATHERIZ_SUPERUSER_PASSWORD` for the initial superuser).

Game folders require `GameSettings.cs` + `*.csproj` (created by `new`). Running a game-folder command outside a game folder will fail with `Cannot determine save path ...` — create a game folder first.

### telnet_cs pin

`telnet_cs` is pre-1.0 and ships breaking changes between minor versions (its README calls this out), so the
package stays exact-pinned in `Directory.Packages.props` — float only deliberately. The Atheriz telnet adapter
(`TelnetCsWriter` / `TelnetProtocol`) targets the 0.20.0 contract: the ECHO API (`ServerSession.SetEchoAsync` /
`WriteWithEchoAsync`, new in 0.13.0), the clean-close guarantee (peer FIN / TLS close_notify unwind the
session), the latched handshake-deadline mapping (`TimeoutException`, never raw OCE), the end-of-stream drain
(no CR LF truncation), and the single verdict filter (`AcceptFilter` takes `AcceptDecision`; the bool form is
gone). 0.17.0–0.19.0 add nothing the adapter uses: 0.17 adds a client-side `CreateAsync` factory and latches
the TLS flag at session construction (MCCP correctly refused over TLS); 0.18 renames only client-side/relocated
types (`BaseClient` to `TelnetSessionBase`, `MccpWriteFilter` to `telnet_cs.IO`, `DuplexEnd` top-level) and folds
`ServerSession.SetTimeout` into the settable `Timeout` property (the adapter never calls it); 0.19 removes the
blocking `Client` constructors (`CreateAsync`-only; the adapter never constructs a client); 0.20 is a
net11.0-only retarget with no public API changes. No wire, preset, or default changes.

## Project Layout

```
Atheriz.sln
src/
  Atheriz.Core/          # engine
  Atheriz.Server/        # host (wwwroot/, web/)
  Atheriz.GameTemplate/  # template for `new`
webclient/               # webclient source (vite, xterm.js, drawing editor)
tests/
  Atheriz.Core.Tests/    # engine + server tests
atheriz.sh / atheriz.cmd # launch wrappers
build.sh / build.cmd     # build webclient + server
```
