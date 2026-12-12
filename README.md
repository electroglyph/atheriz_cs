# AtheriZ — C# Port

(everything here is 100% clanker generated, but i've tried to do it as sanely as possible)

C# port of `atheriz` (Python MUD server) on **.NET 11** (C# 15, `net11.0`). Core engine is in `src/Atheriz.Core`, the server in `src/Atheriz.Server`, and game templates in `src/Atheriz.GameTemplate`. The webclient (terminal + drawing editor) is included — see the [changelog](CHANGELOG.md) and the [webclient changelog](webclient/CHANGELOG.md). User guides (install, game creation, commands, hosting, saves, plugins) live in [docs/](docs/README.md).

## Prereqs

- **Stable .NET 11.0 SDK** (`11.0.100` or a later 11.0 feature band or patch, see `global.json`):
  ```bash
  dotnet --version
  ```
- **Node.js `^20.19.0 || >=22.12.0`**, **npm**, and **Git** for webclient builds:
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

### Linux

Install the .NET 11 SDK from your distribution's feed when it provides the required version. Otherwise use Microsoft's .NET 11 binaries and follow its instructions for dependencies and `PATH`. [Download .NET 11](https://dotnet.microsoft.com/en-us/download/dotnet/11.0) · [Install .NET on Linux](https://learn.microsoft.com/en-us/dotnet/core/install/linux)

For distro-packaged .NET, install the ASP.NET Core targeting pack matching the SDK if it ships separately. For web builds, install Node.js and npm at the versions above, plus Git. [Node.js downloads](https://nodejs.org/en/download)

### macOS

Install the .NET 11 SDK for Arm64 on Apple Silicon or x64 on Intel. For web builds, install Node.js, npm, and Git. [Install .NET on macOS](https://learn.microsoft.com/en-us/dotnet/core/install/macos) · [Node.js downloads](https://nodejs.org/en/download)

## Build

From the repo root (where `Atheriz.sln` is):

```bash
./build.sh          # builds the webclient and the server
./build.sh --force  # rebuild webclient even if nothing changed
# Windows: build.cmd / build.cmd --force
```

The first run takes a bit (downloads webclient dependencies and copies fonts). Later runs reuse the bundle when the tracked webclient inputs and staged outputs match. The web build checks the upstream xterm.js overlay revision over the network.

You can also build with plain `dotnet`:

```bash
dotnet build Atheriz.sln -c Release
```

## Run

All commands work through the launch scripts:

```bash
./atheriz.sh --help
./atheriz.sh new /tmp/MyGame          # create, seed, and start the game

# Windows: atheriz.cmd --help / atheriz.cmd new MyGame
```

That creates `MyGame.csproj` (+ `.Host.csproj`/`HostProgram.cs` typed host), `GameSettings.cs`, etc., plus `save/`, `secret/` and `web/` (with the webclient) — and its own `atheriz.sh` / `atheriz.cmd` launchers plus `build.sh` / `build.cmd` build scripts (see below).

`new` seeds a world and starts the server in the background by default. Connect at `http://localhost:9999/` or use telnet on port `4444`. To run the same game in the foreground later, stop it first and run `./atheriz.sh start --foreground`.

Games start in gateway mode by default. Use `reload` or `restart` to rebuild changed server and game code while WebSocket and Telnet clients stay connected. For direct hosting, use `start --gateway false`. In that mode, `reload` updates plugins in place and `restart` replaces the direct server, disconnecting clients. See [gateway operation and limits](docs/07-server-lifecycle-cli.md#gateway-mode).

For a non-interactive `new` (scripts, CI), pass the superuser credentials via the environment instead of the prompts:

```bash
ATHERIZ_SUPERUSER_USERNAME=admin ATHERIZ_SUPERUSER_PASSWORD=admin1234 ./atheriz.sh new /tmp/MyGame
```

From inside your game folder — every new game gets its own `atheriz.sh` /
`atheriz.cmd`, so you never need to go back to the repo root (they forward
to the engine; override its location with `ATHERIZ_ROOT` if it moved):

```bash
cd /tmp/MyGame
./atheriz.sh create myaccount MyChar s3cretPass
./atheriz.sh reload
./atheriz.sh stop --port 9999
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

Both commands also check for stale webclient assets. Stop and start the game to update the gateway itself or change listening ports. A failed game build leaves the current game running. The web step is equivalent to running this from the repo root:

```bash
dotnet src/Atheriz.Server/bin/Release/net11.0/Atheriz.Server.dll deploy game --web-root "/tmp/MyGame/web"
```

If you prefer `dotnet` directly:

```bash
dotnet run --project src/Atheriz.Server -- --help
# game-folder commands need to keep your current directory as the game folder,
# so use the built dll:
dotnet build src/Atheriz.Server -c Release
cd /tmp/MyGame
dotnet /absolute/path/to/Atheriz.Server.dll create myaccount MyChar s3cretPass
```

The server also supports `restart` and `test` (`test [args...]` forwards to `dotnet test`; a leading `core` argument is stripped for compatibility).

`/health` is liveness; `/ready` reports whether startup completed. Neither answers while the server is still starting — the HTTP listener is mapped only after `DoStartup` finishes, so a starting server refuses connections until then.

## Test

From the repo root:

```bash
dotnet test Atheriz.sln -c Release              # full suite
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

Atheriz builds against `0.20.0-atheriz.2`, a bundled build of that release with server-side
GMCP support. The package was built from upstream revision `9b7605df77a9d6629e5e7db8c9970b7db91f9302`.
The package, BSD license and source patch are in `vendor/telnet_cs`, which the solution
adds as a local NuGet source.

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
