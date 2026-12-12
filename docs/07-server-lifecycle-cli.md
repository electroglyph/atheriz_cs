# Running the server

> Run, stop, restart, reload, wipe, and populate a game from the command line.

Game-folder commands need your current directory to be the game folder, so run them through the game folder's own launcher (`./atheriz.sh ...`). See the [changelog](../CHANGELOG.md) for release history.

## 1. CLI overview

Every invocation starts at `Program.cs`, which hands off to `AtherizCli.InvokeAsync` (System.CommandLine 3.0.0). There are 9 public commands plus an internal `takeover` helper used by restart handover (and a hidden `setup` used by `new`):

```bash
./atheriz.sh start --help
./atheriz.sh stop --help
./atheriz.sh restart --help
./atheriz.sh reload --help
./atheriz.sh reset --help
./atheriz.sh create --help
./atheriz.sh new --help
./atheriz.sh test --help
./atheriz.sh deploy --help   # deploy game --web-root <dir>: stage webclient bundles into a game web folder
```

Or with a built DLL directly (same arguments after `--` with `dotnet run`):

```bash
dotnet run --project src/Atheriz.Server -- --help
dotnet src/Atheriz.Server/bin/Release/net11.0/Atheriz.Server.dll start --foreground
```

Global flags (accepted by the commands that need them):

| Flag | Meaning |
|---|---|
| `--port/-p <n>` | Web port override. Glued forms `-p1234` and `-p=1234` are normalized to the same value. |
| `--telnet-port <n>` | Telnet port override. Env `ATHERIZ_TELNET_PORT` (plus the `Atheriz__TelnetPort` alias) sets the same value without a flag. |
| `--host <ip>` | Bind address. Must parse as an IP address, otherwise the command exits with code 2. |
| `--foreground/-f` | Stay in-process. `start`, `new`, `reset`, and `restart` all default to background operation; pass `--foreground` (or `-f`) to keep the server in your terminal instead. |

Background is the default everywhere it applies. Foreground is the opt-in for debugging, containers, and watching log output live.

## 2. `start`: foreground vs background

```bash
cd mygame
./atheriz.sh start --foreground   # stay attached
./atheriz.sh start                 # background (default)
```

Foreground runs `ServerHost.RunForegroundAsync`: Kestrel plus the telnet hosted service in-process, log output on your terminal, Ctrl+C shuts down cleanly.

Background spawns a detached child (`start --foreground` with `ATHERIZ_DAEMON=1` in its environment) and then polls readiness for up to 120 seconds before reporting success. The readiness check requires both halves to agree:

- the pid claim in `save/server.pid` equals the child pid just spawned, and
- the configured web port is listening, when web hosting is enabled.

Only then does the parent print its started banner. If the poll times out, the parent reports failure — check `save/server.log` (see §12).

```
              ┌─────────────────────┐
              │ ./atheriz.sh start  │
              └─────────┬───────────┘
                        │
              --foreground? ──yes──▶ RunForegroundAsync in-process
                        │
                        no
                        ▼
           spawn detached child (start --foreground + ATHERIZ_DAEMON=1)
                        │
                        ▼
           120 s readiness poll: child owns pid claim AND web port is listening (if enabled)?
                  ┌──────┴──────┐
                 yes            no ──▶ report failure, read save/server.log
                  ▼
           print started banner
```

An unsafe `--host` value is refused before anything binds. If you need a public bind, set an explicit IP address via `--host` (must parse as IP, else exit 2) and confirm your firewall and TLS story first (see [Hosting and configuration](08-hosting-configuration.md)).

## 3. `stop`: graceful shutdown first, verified kill second

```bash
cd mygame
./atheriz.sh stop
```

Stop is two-phase, and the phases run in order:

```
  ./atheriz.sh stop
        │
        ▼
  (a) POST /_internal/shutdown via ShutdownClient (TLS-flip retry)
        │
        ├── Accepted ──▶ wait for the selected port to close
        │
        ├── AuthRejected ──▶ abort, do NOT kill (token mismatch — fix secret/admin.token)
        │
        └── unreachable / refused ──▶ phase (b)
                                      │
        (b) verified kill: PidFile.TryReadPid + IsServerProcess
            (+ test-host exclusion) + IsProcessListeningOnPort
            + terminal re-verify, then Kill → wait 3 s → Kill
            (SIGKILL on Unix; there is no separate graceful step — use the
            HTTP shutdown path first for a clean stop)
```

Phase (b) is the verified kill: pid claim, process identity, port listener, then Kill → wait 3 s → Kill (SIGKILL on Unix; no graceful step — the HTTP shutdown path above is the graceful stop).

Two refusal cases protect you from shooting the wrong process:

- No pid file but something is listening: stop refuses. Reconcile the stray listener by hand instead of letting the tool guess — or accept the guess explicitly with `./atheriz.sh stop -f`, which kills every process holding the port listener.
- A pid file naming a process that fails verification (not a server, not listening, recycled pid): stop refuses. `./atheriz.sh stop -f` kills the named pid without verification.

## 4. Restarting the server

### Gateway mode

New games and normal starts use the gateway by default. To switch a running direct server to gateway mode, run these commands inside the game folder.

```bash
./atheriz.sh stop
./atheriz.sh start
```

On Windows use `atheriz.cmd` with the same arguments. Add `--foreground` to the start command to keep the gateway in the terminal. Use the same game folder and save path for lifecycle commands.

The gateway holds the public WebSocket and Telnet connections while the game process changes. Run either `reload` or `restart` from the CLI or as a superuser in the game. Both commands rebuild changed server and game code while play continues, then checkpoint the world and switch to a new game process. Existing players can type during the brief save and load pause. Each connection has a bounded queue. A client exceeding the queue budget can be disconnected. New logins and game HTTP requests must wait for readiness. Browser dashboard sessions and open log streams may need to reconnect.

In-game `reload` and `restart` post progress to the `Server` channel. You can follow project builds, webclient checks and the save and session transfer. The replacement server reports elapsed time when play resumes. If the request is declined or a build fails, the channel shows the reason. The requesting character receives the final result privately if they missed the channel message.

Saved characters retain their room, account, terminal and map settings. Finish any active prompts, guest sessions and nested puppets first. If a restart is declined, finish the blocking interaction and retry. A build or checkpoint failure leaves the current game running. A worker crash or failure after the old worker exits ends continuity. Check `save/server.log`, fix the reported problem, then stop and start the gateway again.

Use a full stop and start for gateway, certificate, port, bind address or incompatible protocol updates. With HTTP enabled, `/health` reports gateway liveness and `/ready` returns 503 during handoff. Telnet-only mode uses local CLI control without opening an HTTP listener. Custom game protocols have no connection continuity guarantee.

### Direct hosting

Use `start --gateway false` to launch a single process. In this mode, `reload` applies compatible game plugins in place. A `restart` replaces the server process and keeps direct hosting enabled. To switch to gateway mode, use `stop` followed by `start`.

```bash
cd mygame
./atheriz.sh restart
./atheriz.sh restart --foreground
```

`restart` builds first, then stops, waits up to 10 s for both ports to free, and starts again. The engine server is rebuilt when stale and every game project is rebuilt, so engine changes take effect on restart; a failed build aborts with the old server still running. Use it to apply settings, port, bind, engine, or host changes. The build pass also checks and deploys webclient assets. The CLI form gives no advance warning beyond the shutdown messages — players just see the connection drop.

The in-game `restart` verb (superuser) runs the same build-first pass, then checkpoints, warns every connected session (`Server is restarting! It will be back up shortly.`), and hands over to a freshly spawned process that binds the same ports — no CLI needed. A failed build or save aborts with the server still running, and overlapping restarts refuse instead of double-spawning. The webclient holds its connection on the warning and reconnects on its own (→ [Connecting: webclient and telnet](09-connecting.md)); telnet clients see only the text notice and reconnect by hand.

## 5. `reload`: apply game code to the running server

```bash
cd mygame
./atheriz.sh reload
```

In [gateway mode](#gateway-mode), the default, this performs the same hot reload as `restart`. Each handoff requires a checkpoint even when `AutosaveOnReload` is off.

### Direct hosting reload

The CLI sends an authenticated request to `/_internal/hot_reload`. The server rebuilds and applies changed game libraries using the same path as the in-game superuser command. If the compiler fails, players continue using the previous code. After 60 seconds the route reports a timeout while work continues in the background. Check `save/server.log` for completion.

Reload checks the engine, game projects, and webclient bundle. It applies compatible game libraries and deploys stale webclient assets to the running game. Refresh open browser tabs after deployment. `AutosaveOnReload` controls the reload checkpoint, including runs where the game code is already current. Restart to run a rebuilt engine or host and to apply settings, ports, TLS, or hosting changes. World setup runs during seeding.

The intended loop is edit → reload → verify. The per-game launcher shortens nothing semantically, just combines steps:

```bash
cd mygame
./build.sh --reload   # build, then ask the running server to check
```

Run `--reload` to apply the local build to the running game. [Custom code and reload](11-custom-code-plugins.md).

## 6. `reset`: wipe the world and reseed (always asks)

```bash
cd mygame
./atheriz.sh reset
```

`reset` always prompts `[y/N]` and there is no `--force` or `--yes` flag by design — wiping is destructive and the prompt is the guardrail. Answer anything but `y`/`Y` and nothing happens.

With confirmation, the engine server is rebuilt when stale and every game project is rebuilt first — a failed build aborts with the world and any running server untouched. Then the sequence is:

1. Port-listener guard over the override, configured, and telnet ports.
2. Stop the live server if one is claimed.
3. Take `.wipe-lock` so concurrent savers stay out.
4. Park background savers through `DbWriteGate` (30-second hold).
5. `CloseDatabase`, then `GuardWipePath` verifies the wipe target is really inside this game folder's `save/` tree — a guard failure aborts the reset rather than deleting the wrong directory.
6. Recursive `save/` delete (a file-sweep variant on Windows, where memory-mapped files behave differently), then re-create the directory and `ReopenDatabase`.
7. `InitialSetup.RunSetup` runs game setup when available or seeds the default `limbo` world. For the default setup, supply `ATHERIZ_SUPERUSER_*` to seed an admin account.
8. Start the server again (background by default, `--foreground` if you passed it).

What this means for you: `reset` destroys players, rooms, builds, and history, then gives you a fresh world with the same game code. Back up `save/` first if there is anything you want to keep — the backup procedure is in [Saves and backups](10-persistence-saves.md).

## 7. `create`: add an account (live server first)

```bash
cd mygame
./atheriz.sh create myaccount MyChar s3cretPass --port 9999
```

Arguments are `create <account> <character> <password>`, with optional `--port` pointing at the live server when it is not on the default port.

Live-server first: the handler posts to `/_internal/create_account` (request cap 64 KB). The server validates the names and password, then runs `ServerEvents.AtCharCreate` under the creation lock, inside a 60-second watchdog in `AdminRoutes` — the same watchdog shape as `reload`. Too-fast repeat creation from the same source is rejected by the creation throttle; wait and retry.

Offline creation happens only if the live server is unreachable AND no live pid claim exists. The double liveness check (probe, then re-check around the database load) prevents creating the same character twice — once in memory, once on disk. Offline creation opens the database (`EnsureCreated` + `LoadObjects`), runs `AtCharCreate` against the loaded world, and saves.

Name and password rules (letters, length, uniqueness) are enforced the same way in both paths; a rejection message tells you which rule failed. What the new player sees on first login is covered in [Connecting: webclient and telnet](09-connecting.md).

## 8. `new`: scaffold a game folder, then start it

```bash
./atheriz.sh new /path/to/MyGame
./atheriz.sh new /path/to/MyGame --overwrite
ATHERIZ_SUPERUSER_USERNAME=admin ATHERIZ_SUPERUSER_PASSWORD='s3cret!' ./atheriz.sh new /path/to/MyGame --overwrite
```

Accepted flags: `--overwrite`/`--force`, `--port`, `--host`, `--telnet-port`, `--foreground` (background start is still the default unless you pass `--foreground`).

Folder-name rules: the last path segment becomes the game identifier and must be a valid identifier — C# and Python keywords are both rejected (so `class`, `pass`, `event`, and friends are out). Refusals to know:

- `DenyRoot`: you cannot scaffold directly onto a filesystem root.
- A nested-folder warning when you run `new` from inside a game folder.
- Without `--overwrite`, an existing target prompts `Replace files? (y/n)` and aborts unless you answer `y`. With `--overwrite`, the handler holds the wipe, refuses when a verified live server owns the target (a `server.pid` naming a live, verified server process — stop it, then retry), wipes `save/**` plus any stale `admin.token`, then scaffolds.

Credentials: the command prompts for a superuser name/password unless `ATHERIZ_SUPERUSER_*` is set in the environment. Those variables are also honored by `InitialSetup.ResolveCredentials` (used by `reset` and first boot), so they are not `new`-only. Non-interactive `--overwrite` requires the env vars — there is nobody to answer the prompt in a pipeline.

What scaffolding writes: the `<Game>.csproj` project file, `<Game>.Host.csproj` plus `HostProgram.cs` (the executable typed host), `GameSettings.cs`, `README.md`, per-game `atheriz.sh`/`atheriz.cmd` forwarders, `build.sh`/`build.cmd`, and the `web/` client overrides, plus `save/` and `secret/` directories created with `0700` permissions and a `.gitignore` covering `save/`, `secret/`, `bin/`, and `obj/`. `secret/` gets `0700`; its contents are covered in §10. After scaffolding, `InitialSetup.RunSetup` seeds the world from the engine template (a brand-new game has no built host binary yet; the game-host `new` path builds the child host first and runs setup through it instead), the process changes into the new folder, and the server starts. Full scaffold mechanics live in [Custom code and reload](11-custom-code-plugins.md); start with [Hosting and configuration](08-hosting-configuration.md) for settings you will want right after scaffolding.

## 9. `test`: run the engine checks

`test` forwards to `dotnet test`, stripping a leading `core` argument first for compatibility (`./atheriz.sh test core ...` runs the same suite without the word `core`). That is all it does — it does not select a core-only project.

## 10. Files that track the server

All paths are inside the game folder:

| Path | Permissions | Purpose |
|---|---|---|
| `save/server.pid` | `0600` | Pid claim for the live server: the pid on line 1, the UTC claim time on line 2. Read by `stop`/`restart`/liveness probes; a claim is rejected when its process is gone or its pid now belongs to a process that started later (a recycled pid). A one-line file from an older engine is still read on the pid alone. |
| `secret/admin.token` | `0600` | Shared secret for `/_internal/*` admin routes, sent as `X-Admin-Token`. A zero-byte file is treated as poisoned and regenerated on next boot. |
| `save/server.log` | — | The server log. Read FIRST on any issue, before curl or `ss`. |
| `save/.wipe-lock` | — | Taken during `reset` wipes so savers and starters serialize against the delete. |

`save/` and `secret/` directories themselves are created `0700`. The database (`save/database.sqlite3`) and the rest of the `save/` layout are covered in [Saves and backups](10-persistence-saves.md).

## 11. Launchers: root scripts, per-game forwarders, builds

Root `atheriz.sh`, `atheriz.cmd` and `atheriz.ps1` locate the server DLL in this order and run the first one found:

1. `Release` build output,
2. `Debug` build output,
3. `publish` output,
4. A fresh Release build of `src/Atheriz.Server` if no DLL exists.

The launcher runs the DLL from the caller's directory so relative game paths resolve there. On `start`, it warns if the staged webclient differs from the sources or the game's copy. Use `./build.sh` to pre-build the engine and webclient.

Per-game forwarders (scaffolded into each game folder by `new`) resolve the engine back to this repo:

- `atheriz.sh`: honor `ATHERIZ_ROOT` if set, else search upward from the game folder for the engine checkout, else fall back to the path baked in at scaffold time.
- `atheriz.cmd`: same three steps (environment override, upward search, baked path) on Windows. Neither forwarder changes directory on your behalf.

`build.sh` / `build.cmd` flags:

| Flag | Effect |
|---|---|
| `--no-web` | Skip the webclient build (fast plugin-only iteration). |
| `--web` | Web redeploy only into `web/` (skip the plugin build). |
| `--reload` | Build, then apply the game update. |
| `--no-engine` | Skip rebuilding the engine itself. |

Root `build.sh` and `build.cmd` both build the engine `Release` only. Either may also rebuild the engine first when the game plugin DLL is stale relative to the engine sources.

## 12. Failure triage: the ordered checklist

Work this list top to bottom; stop at the first step that explains the failure.

1. Read `save/server.log` FIRST. `DoStartup completed` means boot finished; a log stuck at `Starting` means boot hung — the lines above the hang name the subsystem.
2. `curl --max-time 5 http://localhost:9999/health` must return `{"status":"ok",...}`. Connection refused means nothing is listening; a `200` with an error body means the host is up but the app layer failed.
3. `ss -lptn 'sport = :9999'` must show `LISTEN`. No listener, no server — compare against the pid claim in `save/server.pid`.
4. Connect the webclient and run `look`: a fresh game answers with `limbo`. `You are nowhere.` means the character has no location (reseed or repuppet; see [Connecting: webclient and telnet](09-connecting.md)).
5. Check the pid claim: does the pid on line 1 of `save/server.pid` exist, is it this server, and did its process start no later than the claim time on line 2 (a later start means the OS recycled the pid)? Stale claims after a crash are normal — clear them by starting fresh, not by hand-editing the database.
6. If a listener remains, inspect its process identity and the claim timestamp before taking action. Confirm that the port closes when the server stops.

## 2.1 Background daemon details

The detached child redirects stdout/stderr to `/dev/null`; the readable trail is `save/server.log`, written by the logger. A crash during `DoStartup` still leaves a readable trail via `DaemonCrashLog` — the parent's readiness poll simply times out and points at the log. `DaemonDetach` owns the platform split (process-group detach on Unix, creation-flags detach on Windows) and `DaemonSpawner` owns the argument forwarding: every flag you passed to `start` (port, host, telnet-port) is forwarded to the child verbatim, which is why `--port 1234` on the parent produces a child listening on 1234 and a readiness poll against 1234.

```bash
cd mygame
./atheriz.sh start --port 1234 &
echo "parent returned, polling..."
for i in $(seq 1 25); do
  curl --max-time 5 -sf http://localhost:1234/health && break
  sleep 5
done
```

Expected: the parent returns within the 120-second poll with a started banner naming the pid; the curl answers `{"status":"ok",...}`. If the parent instead reports failure, the child pid in the message is the process to look up in `save/server.log` — do not guess at other pids.

## 3.1 Stop transcripts

Clean stop of a live server:

```bash
cd mygame
./atheriz.sh stop
echo "exit=$?"
```

Expected: `exit=0`, the log ends with the shutdown save completing, and `save/server.pid` is released. A second `stop` immediately after reports no live server rather than killing anything — the claim is gone, so there is nothing to verify against.

Auth rejection (token mismatch after a manual `secret/` copy, for example):

```bash
cd mygame
./atheriz.sh stop
echo "exit=$?"
```

Expected: nonzero exit, a message naming the token rejection, and the server still running. Fix the token (delete `secret/admin.token` only while stopped, then start to regenerate — see [Hosting and configuration](08-hosting-configuration.md)), never escalate to a manual kill while the server is healthy.

## 5.1 Direct hosting reload transcripts

Happy path after editing game code:

```bash
cd mygame
./atheriz.sh reload
```

Run a changed game command in the same session to confirm the new behavior.

Build failure (you edited game code but it does not compile):

```bash
cd mygame
./atheriz.sh reload
```

Expected: `Reload aborted: build failed (...)` naming the project. The live server keeps running the old logic untouched. Fix the errors and reload again.

No changes (sources and dlls already match):

Expected: `Game code is already up to date.` The result also reports the webclient check. A checkpoint runs when `AutosaveOnReload` is enabled.

Watchdog timeout (a very large build that exceeds 60 seconds):

Expected: HTTP `200` with `{status:error}` naming the watchdog, while the check continues in the background. Wait, watch `save/server.log` for the completion line, and do NOT fire a second reload on top — a reload already in progress makes the next one report `Reload already in progress; skipping.` instead of queueing.

## 8.1 `new` transcripts and identifier rules

Happy path:

```bash
./atheriz.sh new /path/to/MyGame
```

Expected: scaffold banner listing the written files, `save/` + `secret/` present with `0700` modes, then startup banners ending in `DoStartup completed`. Open the webclient, `look` → `limbo`.

Non-interactive (pipelines, containers):

```bash
ATHERIZ_SUPERUSER_USERNAME=admin ATHERIZ_SUPERUSER_PASSWORD='s3cret!' ./atheriz.sh new /path/to/MyGame
```

Expected: no prompts, credentials taken from the environment. Without the variables and without a terminal, `new` aborts rather than inventing credentials.

Identifier rules (last path segment becomes the game name):

| Name | Accepted? | Why |
|---|---|---|
| `MyGame` | Yes | Plain identifier. |
| `my_game2` | Yes | Underscores and digits (not leading) are fine. |
| `class` | No | C# keyword. |
| `pass` | No | Python keyword — both languages are checked. |
| `my-game` | No | Dashes are not identifier characters. |
| `` (empty) | No | Missing name. |

`--overwrite` on an occupied target:

```bash
./atheriz.sh new /path/to/MyGame --overwrite
```

Expected: live-server probe first (a verified live `server.pid` on the target aborts the wipe — stop it, then retry), then `save/**` plus any stale `admin.token` removed, then a clean scaffold. The probe is what makes `--overwrite` safe to retry: it never deletes a world out from under a running server.

## 11.1 Build-flag recipes

```bash
./build.sh              # full: engine (when stale) + plugin + web redeploy into web/
./build.sh --no-web     # fast iteration: plugin only, skip the client rebuild
./build.sh --web        # web redeploy only into web/ (skip the plugin build)
./build.sh --reload     # build, then apply the game update
./build.sh --no-engine  # skip the engine rebuild (plugin + web only)
```

Staleness warnings from `atheriz.sh` name the direction: webclient sources newer than the staged copy mean rebuild the client; a game plugin newer than the engine sources can trigger an engine rebuild first (per-game `--no-engine` skips that freshness check). Either warning clears with a successful build. `new` checks the web bundle while scaffolding. `create` adds an account and character.

## 12.1 Triage session transcript

A healthy game folder answers every step:

```bash
cd mygame
tail -5 save/server.log
curl --max-time 5 http://localhost:9999/health
ss -lptn 'sport = :9999'
cat save/server.pid
```

Expected: the log tail shows `DoStartup completed`; the curl prints `{"status":"ok",...}`; `ss` shows a `LISTEN` row for the server pid; the pid file matches that pid. In the webclient, `look` describes `limbo`.

A hung boot can leave the log stuck at `Starting` with no `DoStartup completed`. Both probes can refuse connections until the listener opens. Read upward from the hang line — the subsystem named there is the one to investigate, and its settings are in [Hosting and configuration](08-hosting-configuration.md).

Under the hood: CLI parsing lives in `src/Atheriz.Server/Cli/AtherizCli.cs` with one handler file per command (`NewHandler`, `CreateHandler`, `ResetHandler`, `ReloadHandler`, `StopHandler`, `RestartHandler`, `TestHandler`, plus `DaemonSpawner`, `DaemonDetach`, `DaemonCrashLog`, `ShutdownClient`, `ProcessHelper`). Process identity checks (`IsServerProcess`), port-liveness probes (`IsProcessListeningOnPort`, `WaitForPortFreeAsync`), pid-claim management (`Infrastructure/PidFile.cs`), admin-token persistence (`Infrastructure/AdminToken.cs`), and the template scaffolder (`Infrastructure/GameTemplateGenerator.cs`, wired through `NewHandler`) back every behavior above. Boot and shutdown sequencing (`Infrastructure/ServerLifecycle.cs`: `DoStartup` / `DoShutdown` / `DoReload`) and the admin-route watchdogs (`Hosting/AdminRoutes.cs`) are detailed in [Hosting and configuration](08-hosting-configuration.md).

---
Next: [Hosting and configuration](08-hosting-configuration.md)
