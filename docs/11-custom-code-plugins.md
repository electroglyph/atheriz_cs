# Custom code and reload

> Where game code lives, how to replace types, how to reload.

## 1. Plugin model: your game compiles into a typed host

Your game is a plain C# class library, compiled together with its
executable host (`<Game>.Host.csproj`, `HostProgram.cs`). No game dll
means engine-only boot. At startup the host runs its generated bootstrap
(`Atheriz.PluginGen`), which registers every `[EntityReplacement]` pair,
the persisted game subtypes, and the game setup factory — directly, with
no assembly scan and no late-bound construction.

What reload does not do, explicitly:

- It does not reseed the world. New-game seeding runs at `new`/`reset`
  time, never on reload.
- It does not touch `save/` except through the normal checkpoint paths.
  It never reseeds or wipes.
- It does not drop connections and it does not swap live types.
  Sessions, sockets, puppets, and the objects behind them stay exactly as
  they are until the operator restarts; only the freshly built binaries on
  disk change.
- It does not re-read settings, ports, TLS, or hosting mode. Those need
  `restart` (→ [Running the server](07-server-lifecycle-cli.md)).
- It does not rebuild the webclient. Client files ship via
  `./build.sh --web` (→ [Webclient: terminal client](12-webclient.md)).
- It does not reload engine code in place. Edits under `src/` need a
  rebuild plus `restart` (new process), never just `reload`.

## 2. Reload: build first, then restart to load

Reload checks the running server's game-host projects and tells you what
to do next. Both entry points — the in-game `reload` verb and
`./atheriz.sh reload` (which POSTs to `/_internal/hot_reload`) — run the
same server-side build-first path: stale game-host projects are rebuilt
(`dotnet build -c Release`, 10-minute timeout) before anything is
reported. A failed build aborts with

`Reload aborted: build failed (...). Live code untouched.`

and the live server keeps running the old logic. When nothing changed
anywhere, the check reports `Reload not needed; already up to date.`
When the build changed the binaries, it reports

`Restart required: Built 1 project(s); restart the server to load it. Live code untouched.`

and the new code loads at the next `restart`, when the fresh host binary
boots and its generated bootstrap registers before the world loads.

So the loop is always the same: edit, `reload` (or
`./build.sh --reload`, §5), `restart`, verify in-game. The mechanics
behind one reload, step by step:

1. `POST /_internal/hot_reload` arrives at
   `src/Atheriz.Server/Hosting/AdminRoutes.cs`. A 60-second watchdog
   wraps the work. When the check is still running after 60 seconds, the
   route answers success status with an error body
   (`Reload timed out after 60s; still running in background.`) and logs
   `[HotReload] Reload exceeded 60s watchdog; continuing in background.`
   The check keeps running — the watchdog only frees the HTTP call.
2. The watchdog lives in `AdminRoutes`. It does not live in
   `PluginReloader`, and it does not live in `ServerEvents`. Account
   creation uses the same 60-second shape on the same file.
3. `PluginReloader.ReloadGameLogicWithBuildAsync`
   (`src/Atheriz.Core/Plugins/PluginReloader.cs`) rebuilds stale
   game-host projects first (shorter overloads take just the ticker and
   settings, or just settings), then reports which outcome above applies.
   Nothing is loaded, patched, or re-registered: the world is untouched
   whatever the answer. A repeat check with identical outputs is a no-op
   instead of a second restart demand.

After a restart, walk the world and confirm behavior end to end: `look`
at Town Square, stroll up North Road, pick up the torch, `wave` at a
neighbor. Anything stale — an old description, a burn time that reset —
means the persisted factory missed a field. Fix the factory, rebuild,
and restart again.

## 3. Example: substitute a type without losing saved state

This is the centerpiece of the plugin system. Suppose the tutorial game
shipped a plain `Torch : GameObject` on North Road with a
`RemainingMinutes` property (default 60). Version 2 renames and reshapes
the type into `SmoulderingTorch` with its own tick behavior. Without
migration, the next boot would restore every torch from scratch and every
flame would reset to 60 minutes. Instead, mark the new type as the
replacement for the old one so stored rows restore as the new shape with
their saved state:

```csharp
using Atheriz.Core.Plugins;

namespace MyGame;

[EntityReplacement(typeof(Torch), typeof(SmoulderingTorch))]
public sealed class SmoulderingTorch : GameObject
{
    public int RemainingMinutes { get; set; } = 60;
}
```

How the pieces fit:

- `[EntityReplacement(BaseType, ReplacementType)]`
  (`src/Atheriz.Core/Plugins/EntityReplacementAttribute.cs`) may sit
  on the replacement class or at assembly level, and may repeat
  (`AllowMultiple`). The same mechanism substitutes engine types: pass an
  engine type as the base and your subclass as the replacement, and
  stored instances of the engine type restore as your type at startup.
- The generated host bootstrap turns every valid replacement into a
  persisted restore factory as well as a startup registration
  (`src/Atheriz.PluginGen/PluginBootstrapGenerator.cs`): rows saved as
  the base type convert to the replacement during world load, with their
  saved fields, id references, and migration version preserved. A
  checkpoint afterwards writes the new shape, so the conversion runs
  once, not every boot.
- When game code adds, renames, or drops a persisted field, the
  `GameObjectDtoConverter` subtype factory maps the stored `Version`
  forward field-by-field; unknown versions quarantine the object to
  `limbo` with a log line rather than crashing the load (→ [Saves and
  backups](10-persistence-saves.md)).
- Copy every field that matters for play: burn time, lit/unlit, custom
  tags. Anything you skip restores as the new type's defaults — that is
  the usual cause of "restart ate my torch" reports.

When several replacements belong together, declare them once at assembly
level instead of scattering attributes across classes (the attribute
allows multiples on assemblies too):

```csharp
using Atheriz.Core.Plugins;
using MyGame;

[assembly: EntityReplacement(typeof(Torch), typeof(SmoulderingTorch))]
```

Class-level marks the common case (one replacement next to its type);
assembly-level collects a game's whole substitution list in one file.
Both feed the same old-type to new-type registrations at startup.

Ship it and verify in-game (rebuild, `restart`, then `look` at the
torch and `wave`): the torch is still lit with the same minutes left —
the number carried over instead of resetting, and the session survived
because the restart handover kept it.

## 4. Template scaffold: what `new` builds for you

`GameTemplateGenerator.CreateGameFolder`
(`src/Atheriz.Server/Infrastructure/GameTemplateGenerator.cs:13`) runs
these stages in order:

1. Identifier check: the game name must be a valid C# identifier and must
   not collide with C# or Python keywords.
2. Nested-folder warning when the target sits inside another game folder
   or the engine tree.
3. `DenyRoot` (`src/Atheriz.Core/Utils/PathGuards.cs:82`): refuses
   filesystem roots and other unsafe targets.
4. Exists/overwrite rules: an existing folder needs `--overwrite`, which
   holds the path while scaffolding runs.
5. Credential prompt and validation for the superuser account — or the
   non-interactive `ATHERIZ_SUPERUSER_USERNAME` /
   `ATHERIZ_SUPERUSER_PASSWORD` environment pair, which
   `InitialSetup.ResolveCredentials` also honors, so the variables are not
   `new`-only.
6. Live-server probe: refuses to scaffold over a running server, wipes
   the `save/` leaf, and deletes a stale `secret/admin.token`.
7. `Scaffold()`: writes the project files (table below).
8. `CopyWebFolder()` (`GameTemplateGenerator.cs:894`): stages the default
   web overrides into the game `web/` folder.
9. Creates `save/` and `secret/` with private permissions (0700 on
   POSIX) and writes `.gitignore` covering `save/`, `secret/`, `bin/`,
   and `obj/`.
10. `InitialSetup.RunSetup` with the engine template setup: a brand-new
    game has no built host binary in this process, so the template world
    seeds it. The game-host `new` path builds the child host first and
    runs setup through it instead.
11. Success banner with next steps: start the server, connect, `look`.

Scaffolded files:

| File | What it is |
|---|---|
| `<Game>.csproj` | Your game project (`net11.0`). References the engine by upward-search `ProjectReference`; generated folders get a NuGet-fallback variant instead. This is where all game code lives. |
| `<Game>.Host.csproj`, `HostProgram.cs` | The executable typed host: builds the game library and runs the server with the generated bootstrap. `reload`/`restart`/`reset`/`new` build it first; the server rebuilds it again when stale. |
| `GameSettings.cs` | No namespace, `public static class GameSettings` with only differs-from-default values: `public const string ServerName = "<Game>"` and `public const bool WebclientSyncCheck = true` (game-code convention; server branding comes from `appsettings.json`, §4 of [Hosting and configuration](08-hosting-configuration.md)). |
| `AssemblyInfo.cs` | Assembly metadata for the game. |
| `README.md` | Run and rebuild notes for this game folder. |
| `atheriz.sh` / `atheriz.cmd` | Launcher forwarders with `ATHERIZ_ROOT` override support. |
| `build.sh` / `build.cmd` | Per-game build (`--no-web` / `--web` / `--reload` / `--no-engine`, §5). |
| `web/` | Your overridable client files (→ [Webclient: terminal client](12-webclient.md)). |

Code-generation note: `BuildParamList` (`GameTemplateGenerator.cs:387`),
`BuildArgList` (`:440`), `FriendlyType` (`:335`), and `EscapeCsString`
(`:374`) format generated declaration text — parameter lists and default
values in scaffolded code. That work belongs to engine tooling, not to
game code (§8).

## 5. Per-game build: flags and engine freshness

Run from the game folder:

| Flags | Meaning |
|---|---|
| (none) | Full pass: engine freshness check, game Release build, web redeploy. |
| `--no-web` | Game only; skip the web redeploy. The quick code-iterate loop. |
| `--web` | Web only; redeploy the client without rebuilding the game. |
| `--reload` | After a successful build, ask the running server to check (it rebuilds anything still stale and reports restart-required). |
| `--no-engine` | Trust the current server dll; skip the engine freshness check. |

- Engine-staleness rebuild: the script detects a stale server dll and
  rebuilds the engine first, so a game folder created by an older install
  never runs a host against a mismatched server.
- The game itself always builds Release. `--reload` builds the game,
  then asks the running server to check — the server-side reload (§2)
  rebuilds anything still stale anyway, so the local build is
  belt-and-braces and the server reports whether a restart is required.
  `--web` alone only redeploys the client; add `--reload` to check too.
- Web redeploy ships the client through the engine server's
  `deploy game` verb — full detail in [Webclient: terminal client](12-webclient.md).
- Folders made by `new` get the same script with the same flags from day
  one, so the tutorial loop (edit, `./build.sh --reload`, `restart`,
  playtest) works identically in every game folder.

A full pass with reload looks like this (schematic — exact build lines
come from the compiler, the shape is what matters):

```bash
$ ./build.sh --reload
Checking engine freshness... up to date.
Building game (Release)... succeeded.
Redeploying webclient... done.
Asking running server... Restart required: game code was rebuilt; restart the server to load it.
```

When the engine check reports stale instead, the script rebuilds the
server dll first and the run takes longer once. When the game build
fails, nothing is reported as loadable — fix the errors and run the
script again. The running server is never left half-upgraded: a failed
build simply leaves the previous binaries in place.

## 6. New end-to-end: folder to running game

Flag-by-flag CLI detail lives in [Running the server](07-server-lifecycle-cli.md);
the mechanics live here. Non-interactive creation with environment
credentials:

```bash
ATHERIZ_SUPERUSER_USERNAME=admin ATHERIZ_SUPERUSER_PASSWORD='s3cret-pass' ./atheriz.sh new mygame
cd mygame
./atheriz.sh start --foreground
```

Success looks like this: a folder holding `<Game>.csproj`,
`<Game>.Host.csproj`, `GameSettings.cs`, the launchers, `save/`,
`secret/`, and `web/`; a running server; `save/server.log` showing
`DoStartup completed`; and a client where you can log in with the
superuser credentials and `look` around the starting rooms. Re-running
over the same folder needs `--overwrite` (which re-runs the wipe stages
from §4, step 6):

```bash
ATHERIZ_SUPERUSER_USERNAME=admin ATHERIZ_SUPERUSER_PASSWORD='s3cret-pass' ./atheriz.sh new mygame --overwrite
```

From here the authoring loop from [Creating a game](02-creating-a-game.md)
takes over: add rooms and the torch (§3), register the `wave` command
(→ [Commands](06-commands.md)), edit, reload, restart, playtest.

## 7. Under the hood: what the sections above leave out

Section 1 named the bootstrap; this section adds only what it omitted:

- Host lifetime: game code is a plain class library linked into the host
  binary. There is no unload, no second load, and no in-place type swap:
  the process boots exactly one generation of game code.
- Tick registration: at startup each tickable registers its `AtTick`
  with the ticker through the typed `TickRegistrar`
  (`src/Atheriz.Core/Globals/TickRegistrar.cs`), which tracks its own
  delegates per ticker — repeats are idempotent and deleted tickables
  are evicted by id, with no duplicate ticks.
- Game-setup dispatch: `IGameSetup.DoSetup(SetupOptions)` receives one
  record (`SavePath`, optional `Username`/`Password`/`SecretPath`,
  `Prompt`, optional `Input`) instead of positional strings, and CLI call
  sites pass the host's game setup explicitly into
  `InitialSetup.RunSetup` (`src/Atheriz.Core/InitialSetup.cs:71`) — the
  engine keeps no static slot for game types and never names them.
- Save mechanics after a scaffold or wipe live in [Saves and backups](10-persistence-saves.md);
  threading rules for game code live in [Engine internals](14-engine-internals.md).

## 8. Rules for game code (never-touch list)

- No assembly scanning: register commands with explicit `Add`, branch
  with `switch`/`is`.
- No `System.Reflection` in game code.
- Keep hook and tick handlers brief. Never `Thread.Sleep` or block — game
  logic runs on shared pool and ticker threads
  (→ [Engine internals](14-engine-internals.md)).
- Mutate the world only through `GameObject` and command APIs, so locks,
  dirty flags, and saves stay coherent.
- Never add a project reference to, or a `using` of, another game project
  or private game code. Your game references the engine only.

---
Next: [Webclient: terminal client](12-webclient.md)
