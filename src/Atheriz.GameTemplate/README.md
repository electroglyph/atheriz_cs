# MyGame Template — Atheriz.GameTemplate

C# analogue of `atheriz new my_game` generated folder (ports `atheriz/new.py:784` + `atheriz/initial_setup.py:173`).

## What this is

This project is the reference template. From the repository root, use `new` to generate a game folder, seed its world, and start the server.

```bash
./atheriz.sh new MyGame
```

## Files

- `GameSettings.cs` defines two constants for game code and shows the `[EntityReplacement]` pattern. The server reads settings such as `ServerName`, `WebclientSyncCheck`, `SavePath`, and `SecretPath` from `AtherizSettings`.

The reference project uses the `MyGame` namespace. The generated game also includes `CustomObject`, `CustomNode`, `CustomAccount`, `CustomChannel`, and `CustomScript` starters with virtual hooks you can customize.

## How template discovery works

`Atheriz.Server.Infrastructure.GameTemplateGenerator.CreateGameFolder` scaffolds a new folder by generating equivalent stubs inline (project files, `GameSettings.cs`, `HostProgram.cs`, launchers, `web/` client copy). It validates the folder name, prompts `Replace files? (y/n)` for an existing target unless `--overwrite`, and creates the `save/` and `secret/` directories with mode `0700` on POSIX where supported.

`Atheriz.PluginGen` reads class and assembly `[EntityReplacement]` declarations and emits `GeneratedGameBootstrap` in the game assembly. The executable game host passes that bootstrap directly to startup, which registers replacements and persisted subtypes before loading the world without scanning assemblies or constructing game types late-bound.

## Discovery

The per-game launcher builds `MyGame.Host.csproj` and runs `MyGame.Host.dll`. A failed host build stops the launch instead of starting stale code. Use `reload` to apply compatible game-library changes to a running game. Restart to apply changes to the host entry point, engine, or settings. [Custom code and reload](../../docs/11-custom-code-plugins.md)

## Conventions

- `web/` is scaffolded (templates and static files, copied from the engine baseline) — customize the game copy, never the host `wwwroot/`.
- No Windows ACL hardening: POSIX best-effort `File.SetUnixFileMode` with `try/catch`, `wontfix` on Windows (parent ACL inherits).
- Keep `SavePath` relative (the `"save"` engine default); `PathGuards.GuardSavePath` requires absolute or in-game-folder.
- Declare script classes and any containing classes `partial`. The scaffold references `Atheriz.HookGen` as an analyzer so marked script hooks receive typed registrations at compile time.
