# Webclient: terminal client

> Play through the browser and ship it with your game.

To reach the client you need a running server and its web address (host
and port from the game operator, defaults in
[Getting started](01-getting-started.md)). The client is only a window:
accounts, characters, and the world all live server-side, so anything the
browser forgets (history, settings, sounds) is cosmetic, while anything
the server forgets is a save issue
(→ [Saves and backups](10-persistence-saves.md)).

## 1. Terminal client

Open `/` or `/webclient` in a browser and press Play. The terminal client
gives you three panes and a prompt (details in the table below):

- Output pane: room descriptions, messages, and command results stream here.
- Map pane: renders your surroundings when the game enables maps
  (→ [World and maps](04-world-maps.md)).
- Audio toggle: mutes client sounds without touching the server.

Input basics in one table:

| Key | Effect |
|---|---|
| Text + Enter | Send a command (`look`, `north`, `get torch`, `wave`). |
| Up / Down | Recall earlier input for editing and resend. |
| Audio toggle | Mute client sounds; server-side behavior is unchanged. |

The map pane follows the character: moving updates the surroundings
without a page reload. When the game disables maps, the pane stays empty
— that is configuration (→ [World and maps](04-world-maps.md)), not a
client fault. Overlong input never arrives (silent drop on telnet, socket
close on WebSocket — the 64 KB cap,
→ [Connecting: webclient and telnet](09-connecting.md)): a pasted wall of
text that vanishes was rejected, not lost.

Popup-blocked banner: the map editor opens in a new window or tab. When
the browser blocks it, the client shows a `Popup blocked. ...` fallback
banner with an `Open AtheriZ Draw in a new tab` link instead of the
editor (one div, self-dismissing after 10 seconds) — allow popups for
the game address and open the editor again. Nothing is broken; the
browser simply refused the window. Repeating the launch within a second
is throttled (`Draw launch throttled; ...`) rather than opening a second
tab; the latest grant is kept, so waiting a moment and retrying opens
the current session.

Prompt behavior, one line: typed input echoes locally and the prompt redraws after each burst, so a late `wave` is lag, not a lost keystroke — resend only after the output settles.

Restart behavior, one paragraph: an announced restart shows `======== The server is restarting. Waiting for it to come back up...` and the client redials quietly for up to five minutes without counting the attempts, then returns to the login prompt by itself — log back in, no page reload needed. Past the wait the terminal says `Connection lost. Reload the page to reconnect.` Unannounced drops (blips, crashes, CLI restarts) still print the per-attempt `Connecting...` / `Connection lost. Retrying...` lines under the normal retry budget (→ [Connecting: webclient and telnet](09-connecting.md)).

The map pane keeps the last map and its highlights visible through a disconnect. The next session's first fresh map replaces that retained view. The pane draws player and legend markers over the terrain, with path highlights still visible beneath them.

## 2. Fonts

Two tiers, one paragraph: a set of bundled families ships with the client
and works with no build step, while the full catalogue offers more faces
that each player picks from settings. Font choice is per player and
reversible — nothing a builder picks constrains what a player reads with.
When text renders as boxes or the wrong face after a redeploy, the cause
is almost always the stale-client chain in §3 (old bundle, old catalogue
reference), not the setting itself: redeploy, hard-refresh, and only then
suspect the font files. Screen-reader players should prefer the plainest
bundled face and leave styling to the terminal: fewer glyphs, fewer
surprises.

## 3. Deploy to your game

Source of truth first: the client is built from `webclient/src/`, plus a
game's `web/` overrides. Never hand-edit the installed `wwwroot/` — the
next redeploy overwrites it, and your edit vanishes without a trace. For
orientation, the installed tree holds the two entries plus their assets:
`webclient/` (terminal client), `atheriz_draw/` (map editor,
→ [Map editor](13-map-editor.md)), `assets/`,
`fonts/`, and the shared runtime files. The host selects one static directory. Game `wwwroot/` takes priority over `web/static/`, and either takes priority over the installed baseline. Keep the whole bundle in the selected directory. The landing template is selected separately. See [Hosting and configuration](08-hosting-configuration.md).

The engine server's `deploy game` verb stages bundles into a game web
root (`--web-root` required; `--no-clean` keeps files the stage would
otherwise remove):

```bash
dotnet src/Atheriz.Server/bin/Release/net11.0/Atheriz.Server.dll deploy game --web-root mygame/web
```

- Day to day you rarely call it directly: per-game `./build.sh [--web]`
  redeploys for you (`--web` for web only, default for plugin plus web;
  flag table in [Custom code and reload](11-custom-code-plugins.md)).

`WebclientSyncCheck` (engine default true,
`src/Atheriz.Core/Settings/AtherizSettings.cs:69`): at
startup the server compares the game’s `web/` files against the engine’s shipped baseline and logs a warning when they drift. A drift warning after a
client upgrade means exactly one thing — rebuild and redeploy the
client. The switch the server reads is the live `Atheriz:WebclientSyncCheck`
setting (the game folder's `appsettings.json` overrides it per game);
the matching `GameSettings.cs` constant in new folders is game-code
convention, not the server switch. Leave the check on: silencing hides
real drift — prefer a redeploy so the warning has nothing to report.

Stale-client checklist, in order: confirm the redeploy finished
(`build.sh` prints the web step), hard-refresh the browser (entry HTML is
uncached but the browser may still hold it), then compare the served
bundle hash against the engine source. When all three agree and the page
still looks old, the override in the game `web/` folder is shadowing the
new file — inspect the override before touching anything else.

Cache notes, briefly: hashed bundles serve immutable with long cache
ages, `.wasm` shorter, entry HTML uncached — the full table lives in
[Hosting and configuration](08-hosting-configuration.md). After a
redeploy, hard-refresh the browser when the old client lingers; the
server already serves the new files.

---
Next: [Map editor](13-map-editor.md)
