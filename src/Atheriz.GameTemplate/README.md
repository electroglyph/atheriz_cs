# MyGame Template — Atheriz.GameTemplate

C# analogue of `atheriz new my_game` generated folder (ports `atheriz/new.py:784` + `atheriz/initial_setup.py:173`).

## What this is

This project is the template source for `atheriz-cs new <name>`. The CLI copies/scaffolds these files into the target folder. You can also use it as a starting point for a game project:

```bash
dotnet run --project src/Atheriz.Server -- new MyGame
cd MyGame
dotnet run --project MyGame.Host.csproj -- start --foreground
# or: ./atheriz.sh start
```

## Files

- `GameSettings.cs` — only the values that differ from the engine defaults (`ServerName`, `WebclientSyncCheck`); `SavePath`/`SecretPath` match `Atheriz.Core.Settings.AtherizSettings` and are inherited, not re-declared. It also documents the `[EntityReplacement]` pattern for games that add custom types later.

`GameSettings.cs` carries `namespace MyGame;`, referencing `Atheriz.Core`. Behavior-empty `Custom*` subclasses are deliberately absent: add one back only when the game actually customizes it, with a comment saying why.

Sample instance: `test/` at the repo root is a live game folder generated from this template
(`test/test.csproj`, `save/`, `secret/`, `web/`). It is private owner code: excluded from
`Atheriz.sln` and the main build per AGENTS.md — build it directly
(`dotnet build test/test.csproj`) when needed. Both share `namespace MyGame`; template is the scaffold source
(`GameTemplateGenerator` copies these stubs), sample is the runnable instance.

## How template discovery works

`Atheriz.Server.Infrastructure.GameTemplateGenerator.CreateGameFolder` scaffolds a new folder either by copying these source files (when available) or generating equivalent stubs inline. It mirrors `new.py:create_game_folder` checks: validates folder name is identifier, refuses if target exists and not empty unless `--overwrite`, creates `save/` (POSIX chmod 0o700 try/catch, no Windows ACLs), prints next-steps.

`Atheriz.PluginGen` reads class and assembly `[EntityReplacement]` declarations and emits `GeneratedGameBootstrap` in the game assembly. The executable game host passes that bootstrap directly to startup, which registers replacements and persisted subtypes before loading the world without scanning assemblies or constructing game types late-bound.

## Discovery

The per-game launcher builds `MyGame.Host.csproj` and runs `MyGame.Host.dll`. A failed host build stops the launch instead of starting stale code. Game-code edits are not loaded into a running process; rebuild and restart to apply them. Engine-only startup remains available when no bootstrap is supplied.

## Conventions

- No webclient: `web/` is intentionally not scaffolded.
- No Windows ACL hardening: POSIX best-effort `File.SetUnixFileMode` with `try/catch`, `wontfix` on Windows (parent ACL inherits).
- Puppet snapshot only `is_pc`/`privilege_level` per AGENTS.md.
- Keep `SavePath` relative (the `"save"` engine default); `PathGuards.GuardSavePath` requires absolute or in-game-folder.
- Declare script classes and any containing classes `partial`. The scaffold references `Atheriz.HookGen` as an analyzer so marked script hooks receive typed registrations at compile time.
