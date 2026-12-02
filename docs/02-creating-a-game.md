# Creating a game

> Scaffold a folder, add rooms, a torch, and a wave command, then play them.

## 1. Create the folder

If you already created `/tmp/MyGame` in [Getting started](01-getting-started.md), continue from that game folder. Otherwise create it from the repository root. Game-folder commands run from inside the game folder. All of `start` / `new` / `reset` / `restart` default to background; pass `--foreground` (or `-f`) to stay in-process.

```bash
./atheriz.sh new /tmp/MyGame
cd /tmp/MyGame
```

`new` accepts `[--overwrite/--force] [--port] [--host] [--telnet-port] [--foreground]`. Without `--overwrite` (or `--force`), `new` asks `Replace files? (y/n)` before touching an existing folder. With `--overwrite`, stop the game first and back up its world. The command rewrites scaffold files and wipes the target's `save/` contents.

`new` prompts for superuser credentials. For scripts and CI, pass them through the environment instead:

```bash
ATHERIZ_SUPERUSER_USERNAME=admin ATHERIZ_SUPERUSER_PASSWORD=admin1234 ./atheriz.sh new /tmp/MyGame
```

The folder name becomes a C# identifier for the game project, so names with spaces or leading digits are rejected with an identifier error (C# plus Python keywords are checked). Creating directly on the filesystem root is refused (`DenyRoot`), and nesting a game folder inside another live game folder warns — pick an empty directory.

Success looks like this: a folder holding `MyGame.csproj`, `GameSettings.cs`, `AssemblyInfo.cs`, `README.md`, `atheriz.sh` / `atheriz.cmd` / `atheriz.ps1`, `build.sh` / `build.cmd` / `build.ps1`, and `.gitignore`, plus fresh `save/`, `secret/`, and `web/` directories.

## 2. Tour the scaffold

| File | What it is | What you do with it |
|---|---|---|
| `MyGame.csproj` | Game library targeting `net11.0`. The scaffold uses project references when it finds the engine checkout and emits package references otherwise. | Add game code here. |
| `MyGame.Host.csproj` and `HostProgram.cs` | Executable host that loads the game library and passes a generated bootstrap to the server. | Register startup commands here. |
| `CustomObject.cs`, `CustomNode.cs`, `CustomAccount.cs`, `CustomChannel.cs`, `CustomScript.cs` | Starter classes with overrides that forward to the engine. Add behavior in the overrides and register the types your game uses. |
| `GameSettings.cs` | Two `const` overrides (`ServerName`, `WebclientSyncCheck`) with a doc comment. Doubles as the game-folder marker next to the csproj. | Conventional display name / sync flag for game code; server branding comes from `appsettings.json` (§2). |
| `AssemblyInfo.cs` | Assembly metadata for the game plugin. | Leave alone unless branding the build. |
| `GlobalUsings.cs` | Shared `using` lines in the repo template (generated folders rely on `ImplicitUsings` instead and do not get this file). | Copy one in if the game wants project-wide usings. |
| `README.md` | Per-game readme written by the scaffold. | Notes for anyone joining the game project. |
| `atheriz.sh` / `atheriz.cmd` | Forwarders to the engine launcher. | Run all server commands from the game folder; override the engine location with `ATHERIZ_ROOT` if the repo moved. |
| `build.sh` / `build.cmd` | Per-game build: `--no-web` / `--web` / `--reload` / `--no-engine`. | Rebuild the game, redeploy `web/`, optionally ask the server to check. |
| `web/` | Overridable client files served for this game. | Customize pages and assets; never hand-edit the host `wwwroot/` copy. |

The shape of `GameSettings.cs` (a few lines — no `namespace`, just the class):

```csharp
public static class GameSettings
{
    public const string ServerName = "MyGame";
    public const bool WebclientSyncCheck = true;
}
```

`ServerName` is the scaffold's conventional display name for game code; the banner and `/health` read the server's own `ServerName` setting (`AtheriZ` by default — set `Atheriz:ServerName` in the game folder's `appsettings.json` to brand them, see [Hosting and configuration](08-hosting-configuration.md)). Set `Atheriz:WebclientSyncCheck` in `appsettings.json` to control the startup comparison of the game’s `web/` copy and the engine baseline. `MyGame.csproj` plus `GameSettings.cs` are what make a directory a game folder — running a game-folder command elsewhere fails with `Cannot determine save path ...`.

## 3. Create the rooms and place a torch

In the game folder, create `TutorialCommands.cs` with this builder command. It registers two rooms, links both directions, registers a takeable torch, and moves the builder into the square.

```csharp
using Atheriz.Core;
using Atheriz.Core.Commands;
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;

public sealed class MakeTownCommand : BuilderCommand
{
    public override string Key => "maketown";
    public override string Desc => "Build and visit the tutorial rooms.";
    public override bool UseParser => false;

    protected override void RunPuppetRaw(GameObject puppet, string raw, CancellationToken ct)
    {
        var nodes = GlobalServices.GetNodeHandler();
        var squareCoord = new Coord("town", 0, 0, 0);
        var roadCoord = new Coord("town", 0, 1, 0);
        if (nodes.GetNode(squareCoord) is not null || nodes.GetNode(roadCoord) is not null)
        {
            puppet.Msg("The tutorial coordinates are already occupied.");
            return;
        }

        var square = new Node(squareCoord, name: "Town Square",
            desc: "A cobbled square with a dry fountain at its center.");
        var road = new Node(roadCoord, name: "North Road",
            desc: "A dusty road leading north out of town.");
        nodes.AddNode(square);
        nodes.AddNode(road);
        square.AddLink(new NodeLink("north", roadCoord, ["n"]));
        road.AddLink(new NodeLink("south", squareCoord, ["s"]));

        var torch = GameObject.Create("torch", "A wooden torch wrapped in oil-soaked cloth.", isItem: true);
        ObjectRegistry.AddObject(torch);
        torch.MoveTo(square);
        puppet.MoveTo(square);
    }
}
```

## 4. Add a player command

Append this class to the same file.

```csharp
public sealed class WaveCommand : LoggedInCommand
{
    public override string Key => "wavehello";
    public override string Desc => "Wave at everyone in the room. Usage: wavehello";
    public override bool UseParser => false;

    protected override void RunPuppetRaw(GameObject puppet, string raw, CancellationToken ct)
    {
        puppet.Msg("You wave.");
        puppet.ResolveLocationObject()?.MsgContents($"{puppet.Name} waves.", exclude: [puppet]);
    }
}
```

In `HostProgram.cs`, insert these registrations immediately before the `return await AtherizCli.InvokeAsync(...)` line.

```csharp
Atheriz.Core.Commands.CommandRegistry.LoggedIn.Add(new MakeTownCommand());
Atheriz.Core.Commands.CommandRegistry.LoggedIn.Add(new WaveCommand());
```

## 5. Build and try the commands

From the game folder, restart so the executable host runs its new registration code.

```bash
./atheriz.sh restart
```

Log in with the superuser credentials from `new` and select the seeded character. Run `maketown` once, then try the rooms, item, and greeting.

```text
> maketown
(town,0,0,0)
A cobbled square with a dry fountain at its center.
Exits: north
You see: torch
> north
(town,0,1,0)
A dusty road leading north out of town.
Exits: south
> south
(town,0,0,0)
A cobbled square with a dry fountain at its center.
Exits: north
You see: torch
> get torch
You picked up: torch
> inventory
You are carrying: torch
> wavehello
You wave.
```

Other players in the room see your character name followed by `waves.` Run `drop torch` to leave the torch in the room, then run the admin command `save` to checkpoint your work.

## 6. Iterate

Use `./atheriz.sh reload` after changing compatible game code, such as the body of `WaveCommand`. Restart after changing `HostProgram.cs`, engine code, ports, or settings. The rooms you created persist after a successful checkpoint. Edit them with the builder commands or another game command. [Commands](06-commands.md) · [Custom code and reload](11-custom-code-plugins.md) · [Saves and backups](10-persistence-saves.md)

## 7. Invite someone

On the live server, create an account and character for the new player (no restart needed):

```bash
./atheriz.sh create friendaccount FriendChar s3cretPass
```

The new player opens the webclient, sees the connection banner, logs in with `connect friendaccount s3cretPass`, selects `FriendChar`, and arrives in the world — `look` shows Town Square once Example 1 is loaded. What happens between connect and puppet (banner, login, character select, quit) is in [Connecting: webclient and telnet](09-connecting.md); the CLI side (live-first `create`, offline fallback) is in [Running the server](07-server-lifecycle-cli.md).

---
Next: [Objects: creating and using them](03-objects-library.md)
