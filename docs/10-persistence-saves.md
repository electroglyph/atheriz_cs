# Saves and backups

> When the world is saved, what survives what, how to back up and restore.

## 1. The one discipline

> Load ONCE at startup; the world lives in memory; the database is written ONLY on save (checkpoints and shutdown).

At startup the server loads the saved world into memory. Gameplay mutates live objects. Full checkpoints write pending world changes in a single SQLite transaction. If the write gate is busy for 30 seconds, the checkpoint reports failure without writing world data. Pending changes can be retried on the next save.

What this means for YOU:

- Never read the database file mid-game. No mid-game loads, no per-request queries, no peeking at rows to see live state — the file lags memory by design, so whatever you read there is outdated by definition.
- Never hand-edit `save/database.sqlite3`. Edits made while the server runs are invisible to the live world and overwritten at the next save; edits made while stopped bypass validation and migration. Build in-game or in code, then save.
- A crash loses everything since the last save. There is no write-ahead log of individual actions, no per-command fsync — the unit of durability is the checkpoint. If your players just finished a three-hour build session, save before you `restart`.
- `GameObject.Create()` (and every mutation helper around it) mutates memory. Persistence is not a property of the call — it is a property of the next save. `CheckpointWriter.WriteCheckpoint(...)` coordinates the full save. `ObjectRegistry.SaveObjects()` writes its object section.

## 1.1 The crash story, concretely

Autosave is opt-in (`AutosaveMinutes` defaults to `0`, disabled). Example with 20-minute intervals: 12:00 commits, 12:20 power dies — reboot loads 12:00, the 20 minutes are gone, nothing half-applied. Total rewinds are legible; partial saves would be mysteries.

## 1.2 What the discipline asks of each role

Players: nothing — play normally, and know a crash may rewind to the last save (bounded by the autosave interval when one is set, unbounded back to the last manual save or shutdown otherwise). Report rewinds with times; the log confirms them.

Builders: batch work between saves (§2.3 rhythm — build, confirm commit, continue), and never treat "it works in-game" as "it is stored." Live behavior proves memory; only the commit mark proves durability.

Operators: tune the interval to expected loss tolerance (§7.4), save around events, keep three backup generations (§4.3), and read `save/server.log` before player reports arrive.

Game devs: push durable fields through settable properties (game-dev guidance above), request checkpoints after runtime-created state that matters, and decide per-field what survives reboot (§7.6 scenarios) — the engine persists what you flag, exactly what you flag, nothing more.

## 2. What gets saved

Everything the world needs to resume exactly where it stopped:

| Saved | Examples | Notes |
|---|---|---|
| Objects | rooms, items, characters, accounts | Full state: names, descriptions, tags, containment, scripts bound, dirty-flagged properties via `ISettable`. |
| Rooms, areas, links | area → grid → node tree, `NodeLink` exits | Room links persist with the nodes in `Areas`. The `Transitions` table indexes cross-area links. Maps and legends have their own rows. |
| Doors | door objects + `DoorDto` gate state | Open/locked state persists; a door left locked stays locked. |
| Game time | calendar, tick counters, alarm registrations | Alarms re-register on load, so a bell scheduled before shutdown still rings after. |
| Channels and history | channel membership, `ChannelHistoryEntry` backlog | Bounded — history keeps its cap, not the full scrollback of all time. |
| Bans and cooldowns | character/account `IsBanned` flags | Bans on characters and accounts persist (a flag on the object row) and survive restarts by design; rebooting never clears a ban. Temp IP bans and failed-login windows in `IpBanStore` are memory-only and clear on reboot. |

Safe-immediately vs needs-a-save, from the player's point of view:

| Action | Durable when? |
|---|---|
| `say`, movement, `look` | Position changes are saved at the next checkpoint. Ordinary speech and `look` output are transient. |
| `get`/`put`/`give`, building, linking rooms, locking a door | In memory at once, durable at the next save. A crash before the save rolls them back. |
| `create` (CLI) | Durable before success — the CLI create path checkpoints before printing success. |
| `create` and `new` at the connection screen | In memory at once, durable at the next save. Operators scripting bulk creation through the CLI are covered; in-game creation should save (or `stop`, which saves) before calling it done. |
| Checkpoint / autosave / clean shutdown | Durability points — everything dirty up to that moment is flushed. |

There is no per-action durability knob. If it matters, save; if it does not, the next scheduled checkpoint covers it.

## 2.2 Why nothing is durable immediately (and why that is fine)

Per-action fsync would tax every command with disk latency. Batching into checkpoints keeps play at memory speed; the price is the crash window. Tune it with the interval plus saves around what matters.

## 2.3 Reading the save state from in-game

Players cannot see the checkpoint schedule and should not need to — but builders mid-session can ask the operator "are we saved?" and get a real answer: the superuser `save` command ("`Saving...`" then "`Saved in ... milliseconds.`") plus the `Checkpoints` row (§7.1 table) name the most recent commit. A practical rhythm for build sessions: build for a while, ask for a `save`, hear the confirmation, keep building. The confirmation that matters is the commit mark, not the request — "saving" is a claim, "`Saved in ...`" is a fact, and the journal row (§5 crash anatomy) is the arbiter when the two disagree. (`save export <file>` dumps the object rows to JSON for inspection — same command, data path instead of durability path.)

## 3. `save/` layout: which files matter

All paths below are inside the game folder:

| Path | What it is | Back up? |
|---|---|---|
| `save/database.sqlite3` | The world — objects, maps, doors, time, channels, bans. Back THIS up. | Yes — this is the backup. |
| `save/server.log` | The server log. Diagnose here first on any issue. | Optional (useful context, not world state). |
| `save/server.pid` | Pid claim for the live server (pid + UTC claim time, `0600`). Stale after a crash; never restore this onto another host. | No — exclude from backups, or delete after restore. |
| `save/.wipe-lock` | Taken during `reset` wipes. Transient; never present on a clean stopped server. | No. |
| `secret/admin.token` | Admin-route shared secret (`0600` inside a `0700` `secret/`). Per-boot in web mode: a clean shutdown deletes it and the next boot mints fresh hex — no continuity to preserve. | No. Preserve the password salt and configured TLS files separately. |
| `secret/salt.txt` | The password-hash salt (`0600`). Every stored password hash depends on it — lose it and nobody can log in. | Yes — always with the database. |

The headline rule: `save/database.sqlite3` is the world, and `secret/salt.txt` is its key. Everything else is log, lock, cert, or per-boot secret. A backup that contains the database without the salt restores a world nobody can log into; a backup missing the database contains souvenirs. Copy `secret/salt.txt` (and any TLS pair) next to `save/` in every backup and migration, modes preserved.

`save/` and `secret/` directories are created `0700`; pid and token files are `0600`. Keep those modes on restore — a token file readable by other users leaks admin access to every local account on the machine.

## 3.2 Password salt, TLS files, and admin token

`secret/admin.token` is per-boot: clean shutdown deletes it, next boot mints fresh hex. No continuity to preserve. Rotation is stop-delete-start, never edit.

TLS-adjacent files also live under `secret/` when configured that way (`SslCertFile`/`SslKeyFile` pointing into `secret/` is the common layout). They travel under the same rule: the pair moves with the game, permissions preserved (`0700` dirs, `0600` files), or the new host serves plaintext/fails validation per `AllowInsecureTlsFallback`. A migration checklist that names `database.sqlite3` but forgets the cert pair produces a host that plays over telnet while browsers refuse the TLS front — include the configured certificate and key files with the backup.

## 3.3 What never to touch by hand

- `save/database.sqlite3` while the server runs (stale by design — memory leads, the file follows at save).
- `save/database.sqlite3` while stopped (bypasses validation and migration — a "fixed" row that the loader would have fallen back to base kind or skipped becomes a corrupt world the loader trusts).
- `save/server.pid` (a claim, not config — editing it forges ownership of a process; stale claims clear via start/stop, never via editor).
- `.wipe-lock` / journal spill (transient lock files — deleting a live one un-serializes a wipe or checkpoint in flight).
- `secret/admin.token` content (rotation is delete-while-stopped plus start; editing the hex mid-run races the per-request re-read and locks admin verbs until restart).

Every legitimate change to these files goes through a documented verb: play (memory) → save (checkpoint) → stop/start (`reset` for wipes, delete-plus-start for token rotation). If a procedure in this doc does not name the file, the file is not part of the procedure.

## 4. EXAMPLE — back up and restore

These commands assume the default `save/` and `secret/` paths, a POSIX shell, and the `sqlite3` CLI. Substitute the configured paths if your game uses different ones. Run `save` as a superuser and check for a successful reply. Then stop the server and confirm shutdown in `save/server.log` before running the copy commands.

```bash
cd mygame
./atheriz.sh stop
umask 077
backup=$(mktemp -d /tmp/atheriz-backup.XXXXXXXX) &&
test -f save/database.sqlite3 &&
test -s secret/salt.txt &&
sqlite3 save/database.sqlite3 ".backup '$backup/database.sqlite3'" &&
cp -p secret/salt.txt "$backup/salt.txt" &&
(cd "$backup" && sha256sum database.sqlite3 salt.txt > SHA256SUMS) &&
printf '%s\n' "$backup"
```

After the backup succeeds, start the game again. Keep the printed backup directory. Preserve any configured TLS files and deployed game libraries, including DLLs in `save/plugins/`, with their permissions. SQLite's `.backup` command includes committed pages from the write-ahead log, even if the database still has a WAL file after the server stops. On macOS, use `shasum -a 256` in place of `sha256sum`.

Restore into a stopped game folder. Set `backup` to the directory printed above and verify it before replacing any files. This example moves the current database, possible SQLite sidecars, and salt into a new directory so you can put them back if needed.

```bash
backup=/path/to/atheriz-backup
(cd "$backup" && sha256sum -c SHA256SUMS) &&
umask 077 &&
mkdir -p save secret &&
chmod 700 save secret &&
previous=$(mktemp -d ./pre-restore.XXXXXXXX) &&
(
    set -e
    for file in save/database.sqlite3 save/database.sqlite3-wal \
        save/database.sqlite3-shm save/database.sqlite3-journal secret/salt.txt
    do
        if [ -f "$file" ]; then mv "$file" "$previous/"; fi
    done
    cp -p "$backup/database.sqlite3" save/database.sqlite3
    cp -p "$backup/salt.txt" secret/salt.txt
)
```

After the copies succeed, start the server, test an existing password and character, and verify the restored world (§7.3). `reset` wipes the save directory and seeds a fresh world. Use the restore steps above to recover a backup.

## 4.2 Moving hosts

Transfer the backup directory, TLS files if configured, and the game code and configuration to the new host. Set the destination paths and permissions, then run the restore procedure in §4 before routing players to the new instance. Keep the original host stopped while the new host serves the transferred world so both copies cannot accept independent changes. The admin token is generated on startup or reused locally after an unclean exit.

## 4.3 Backup retention (how many copies to keep)

Keep three generations: last known-good, pre-change, rolling periodic. Name with date and reason, checksum at copy, store off-host. Test restores on staging: an untested backup is a rumor.

## 5. Autosave and shutdown saves

Checkpoints run on a scheduler (`Autosave`) only when the operator opts in: `AutosaveMinutes` defaults to `0` (disabled), and setting it to N enables a checkpoint every N minutes, each flushing dirty objects to the database. Manual `save` (superuser command) and clean shutdown checkpoint regardless of the setting. A checkpoint waits up to 30 seconds to enter the write gate and commits its world changes in one transaction. A timeout returns a failure. Failed sections roll back the transaction, leaving pending changes available for retry. A failed checkpoint logs and continues serving rather than crashing the game.

Clean shutdown saves, unless `AutosaveOnShutdown=false`. `stop` (graceful `POST /_internal/shutdown`), Ctrl+C in `--foreground`, and service halt all funnel through `ServerLifecycle.DoShutdown`, which checkpoints before releasing the pid claim. An unclean kill (power loss, `kill -9`, OOM) skips the save — that is the crash-loses-since-last-save case from §1, not a defect.

`WorldExport` streams live object snapshots to a JSON array file (§7.7) for inspection tooling. Scope is the object table only — map/node/area/transition/door/time rows live in their own tables and are not included, so a complete restore needs the database file, not the export. It reads memory, not the database file, so it reflects the live world including not-yet-saved changes.

`new` and `reset` run world setup. The default setup uses `InitialSetup`, which creates the superuser credentials, the starting areas, and the `limbo` room before the first checkpoint — so even a game stopped seconds after scaffolding has a valid database. Map seeding details live with the world guide in [World and maps](04-world-maps.md).

## 6. Game-dev guidance

- Save-sensitive patterns: anything your code builds at runtime (spawned rooms, granted items, scheduled alarms, channel joins your script performs) exists only in memory until the next save. If your feature creates state players will mourn, trigger or request a checkpoint after creating it rather than assuming the autosave will land in time.
- What survives `reload` vs `restart` vs `reset`: `reload` rebuilds and applies game libraries — world state (positions, contents, time) is untouched either way. `restart` stops and starts the process with a shutdown save in between — state persists, connections drop, settings re-read. `reset` wipes `save/` and reseeds — nothing persists except game code. Pick the weakest tool that does the job.
- For custom data, use `SetPersisted`/`GetPersisted` or implement `SaveExtra` and `LoadExtra` and mark the object modified when its persisted state changes. A plain C# property can be available to `set` without having a persisted representation.
- Never cache a database handle, row, or DTO across a save and write through it later. Handles belong to one load; the checkpoint owns the write path. Your code talks to live objects; the engine talks to SQLite.

## 7.1 Table-by-table: what each row holds

`Objects` — one row per entity with `Id` + `Data` + `Type` + `Version`. `Data` is the serialized `GameObjectDto`: identity, names, descriptions, tags, containment links, bound scripts, dirty-flagged properties, and lock definitions. `Type` identifies the base entity kind. Persisted subtype markers and their versions are stored in the DTO data.

`MapData` — rendered-map backing rows: per-node tiles, legend bindings, and the baked views the map pane and `map` command read. Loaded from `MapData` at boot (deserialized per chunk; corrupt chunks are skipped with a log line) — not reconstructed from `Areas`. Builders editing through mapedit write here through the live objects, never directly.

`Areas` — the area → grid → node tree: region records, floor/zone records, room records with coords. Same-area and cross-area links serialize in each node's `Links` list (not a separate link table) — the directed cross-area `Transitions` index is the second view of that wiring; gates live in `Doors`.

`Transitions` — the directed cross-area transition index. Each ordinary room exit is stored with its node in `Areas`.

`Doors` — door objects plus `DoorDto` gate state: which exit they guard, open/locked state, key bindings. A locked door reloaded stays locked because the gate state is data, not code.

`GameTime` — the single calendar row: tick counters, calendar position, registered alarms. Alarms re-register against the loaded clock at boot, so schedules survive restarts intact.

`Checkpoints` — one journal row (`CheckpointRow`: id 0, `State` dirty/clean, `Token`, `SavedAtUnix`): the writer marks it dirty before the tables commit and clean after. A dirty row at boot means the prior checkpoint has no recorded completion. It can follow a rollback, an interrupted save, or a successful commit whose clean mark failed. Check the log and verify the restored world before making further changes.

## 7.2 The layout on disk (annotated listing)

```bash
cd mygame
ls -la save secret
```

Expected on a running game:

```text
save/
  database.sqlite3   # the world — back THIS up
  server.log         # diagnose here first
  server.pid         # live pid + claim-time claim (0600) — never restore elsewhere
secret/
  admin.token        # X-Admin-Token value (0600 on POSIX)
  salt.txt           # password salt — back up with the database
```

Modes matter: `save/` and `secret/` are `0700`, pid and token `0600`. A listing that shows group/world-readable secrets means the scaffold umask was overridden — fix with `chmod 700 save secret` and `chmod 600 secret/admin.token save/server.pid` (the token regenerates if deleted while stopped; the pid claim releases on shutdown). The only transient resident you may see is `.wipe-lock` during `reset` — it should never survive a clean stop, and a leftover after a crash is diagnostic (the wipe did not finish) rather than state to preserve. The checkpoint journal is a database row, not a file, so it never appears in this listing.

## 7.3 Restore verification transcript

After the §4 restore (stop → copy → perms → start), confirm each layer before inviting players back:

```bash
cd mygame
tail -3 save/server.log
curl --max-time 5 http://localhost:9999/health
```

Expected: `DoStartup completed` in the log tail (the restored database loaded cleanly — migration lines above it name any upgrades applied); `{"status":"ok",...}` from health. Then in-client: `look` in a known room (description + contents match the backup era), `map` toggles cleanly (map subsystem intact), a locked door from before is still locked (door state survived), and the calendar/alarm bell rings on schedule (game-time row intact). Any mismatch means the wrong backup file landed — stop, re-copy, compare checksums (`sha256sum save/database.sqlite3` against the backup copy), start again.

Checksum the backup at copy time and store the hash next to it. A restore that loads but behaves oddly with a mismatched hash is a torn copy (live-copy without stopping, §4 warning); a restore that refuses to load with a matching hash is a version story (database newer than the engine reading it — upgrade the engine, never downgrade the data).

## 7.4 Tuning the checkpoint interval

Set `AutosaveMinutes` to N for a checkpoint every N minutes (`0`, the default, disables the scheduler — then durability is manual `save` plus shutdown saves). The interval trades crash-loss against I/O load:

| Style | Interval feel | Fits |
|---|---|---|
| Frequent | small loss window, steady write load | build events, heavily populated nights |
| Default | balanced | ordinary play |
| Relaxed | larger loss window, light I/O | quiet dev servers, single-player testing |

There is no universally right value — pick by how much loss the players will tolerate. Before a scheduled build session or event, save (or clean-stop and start) so the session begins from a fresh commit; after it, save again so the work is durable before anyone logs off. Operators announcing "saving now" before a `restart` are practicing exactly this: the shutdown save covers it, but a named checkpoint beforehand means the restart itself carries no durability risk.

Crash anatomy, concrete: power dies halfway between checkpoints — same story as §1.1. On next boot the `Checkpoints` row still reads dirty (intent without commit); normal interrupted SQLite transactions roll back at the DB layer, but boot does not restore an earlier checkpoint — it logs `Torn checkpoint detected` and continues with whatever committed. A dirty row means the tables may be torn, so treat the last known-good backup as the good one and keep operator backups for exactly this case. The log says so plainly — read `save/server.log` before player reports arrive, so the announcement ("we lost the last N minutes") precedes the discovery.

## 7.5 Reload, restart, reset: the decision table

| Goal | Command | State | Connections | Settings |
|---|---|---|---|---|
| New game code live | `reload` | kept | kept | not re-read |
| New engine code live | `restart` (builds stale code first) | saved, reloaded | dropped | re-read |
| New settings/ports live | `restart` | saved, reloaded | dropped | re-read |
| Fresh world, same code | `reset` (`[y/N]`, no force) | wiped + reseeded | dropped | kept |
| Durable now | `save` (superuser command) | kept | kept | kept |

When two apply, pick the strongest: settings plus code means `restart` (reload would leave the settings unread); a ruined world plus new code means rebuild + `reset`. Game library changes alone take effect with `reload`. See [Custom code and reload](11-custom-code-plugins.md).

## 7.6 Scenarios: which knob your feature needs

Spawning a quest item at midnight via alarm: the alarm registration persists (`GameTime` row), the spawned item persists from the next save after it appears. A crash before the next checkpoint restores both the old clock state and the old world state. An alarm that was still pending at that checkpoint can fire again when the clock reaches it.

Granting a player a new exit from their room: the node's links persist at the next save. Cross-area links also update the transition index. Verify with `restart` on a staging copy before doing it live — a direction typo persists as faithfully as a correct one, and there is no undo besides another edit plus another save.

Script-bound state (torch burn-down counters, follow-script cursors): persists only what the script pushes through settable properties. Counters kept in private fields tick in memory and reset on load — which is correct for "burns for this session" and wrong for "burns across reboots." Decide per field, push the durable ones through properties (game-dev guidance, third bullet), and document the choice in a code comment so the next dev does not "fix" it.

Channel history your event bot posts: bounded by the per-channel history limit — the last N entries persist, older scrollback does not. Announcements players must keep (event schedules, rule changes) belong in room descriptions or persistent bulletins, not channel backlog.

## 7.7 WorldExport in practice

`save export <file>` writes live object rows as a JSON array, including changes since the last checkpoint. Use it to inspect or compare object data. It excludes maps, areas, transitions, doors, and the clock. Use the database and salt backup in §4 for a restore.

## 7.8 Staging copies (practice without risk)

Every risky operation in this doc — `reset`, migrations, engine upgrades, experimental game code — deserves a rehearsal on a staging copy first: duplicate the game folder (or `save/` + `secret/` into a scratch game folder), run the operation, verify per §7.3, then do it for real. Staging catches the typo'd direction, the forgotten cert pair, the migration that falls back half the world to base kinds — all fixable in scratch, all embarrassing live. The scratch copy's pid claim and ports must differ from the live game (overlapping ports is how staging kills production — the `--port` overlay and a separate folder keep them apart). Delete scratch copies when done playing; a forgotten staging server holding an old world beside the live one is how "which copy is real?" incidents start.

## 7.9 Where to go next

Reload-side mechanics (typed host bootstrap, live game updates, the `build.sh --reload` loop) continue in [Custom code and reload](11-custom-code-plugins.md). The CLI verbs that bracket every procedure here — `stop` (saves on the way down), `reset` (wipes and reseeds), `start` (loads once at boot) — are specified in [Running the server](07-server-lifecycle-cli.md). Ports, binds, and the admin-token gate behind those verbs live in [Hosting and configuration](08-hosting-configuration.md); the login-to-puppet flow players see after every restart lives in [Connecting: webclient and telnet](09-connecting.md).

The one-paragraph version: memory leads, checkpoints commit, crashes rewind to the last commit. Back up `save/database.sqlite3` (plus `secret/salt.txt` and any TLS pair in `secret/`) with stop-then-copy, verify restores per §7.3, keep three checksumed generations, rehearse risk on staging, and push durable game state through settable properties.

## Under the hood: the save machinery

This section names the classes and files behind every behavior above. Mechanics first, file map at the end.

The store is EF Core over SQLite. `AtherizDbContext` exposes one `DbSet` per concern — `Objects`, `MapData`, `Areas`, `Transitions`, `Doors`, `GameTime`, `Checkpoints` — and `AtherizDbContextFactory` resolves the save path (`ATHERIZ_SAVE_PATH` wins over configured `SavePath`; a relative path outside a game folder throws `Cannot determine save path ...`, fixed by running from the game folder). Loading runs once at boot: game assemblies first (so rows convert to game types), then objects with containment, a torn-checkpoint check, map/node handlers, and the game clock. Each load logs and continues past corrupt rows rather than aborting the boot.

Rows are thin; payloads are JSON. `ObjectRow` carries `Id` + `Data` + `Type` + `Version`: `Id` is the stable identity, `Data` holds the serialized `GameObjectDto`, `Type` names the entity kind for the subtype factory, `Version` gates migration. The DTO set (`src/Atheriz.Core/Persistence/Dto/`, 9 files: `GameObjectDto`, `NodeDtos`, `NodeAreaDto`, `NodeGridDto`, `LocationRef`, `LockDefDto`, `EntityKind`, `SaveOperation`, plus the `GameObjectDtoSerializer` helper) is the versioned contract — `GameObjectDtoConverter` runs the subtype factory that rebuilds the right runtime class per `Type`, applying migrations when `Version` lags. Serializer options (naming, null handling, converters) centralize in `JsonOptions` so checkpoint and export agree byte-for-byte.

Writes go through `CheckpointWriter` inside a single SQLite transaction — no file swap. The older swap-a-temp-file-into-place strategy is gone; the transaction is the atomicity. `DbWriteGate` serializes everything that touches the database file: checkpoints, shutdown saves, `reset`'s wipe-and-reopen, offline `create`. During `reset`, the gate parks savers on a 30-second hold while the wipe runs; any holder that cannot acquire in time fails loudly rather than writing into a half-deleted directory. `CheckpointJournal` records checkpoint intent and outcome so a crash mid-checkpoint is identifiable in `save/server.log` on next boot (a missing clean mark leaves the outcome unconfirmed). `DbTransactionHelper` wraps the gated transaction body with rollback-quiet semantics: on failure it rolls back, logs, and lets the server keep running — persistence degrades to "try again next interval" instead of taking the game down.

Supporting cast, one line each:

- `WorldExport` — serializes the live world through the same DTOs for moves and inspection (§7.7).
- `IdGenerator` — the unified in-memory counter backing every new object, node, and channel id; load paths push it forward with `EnsureAtLeast` per row, so ids never collide after restart.
- `SaltProvider` — the single static salt for password hashing, persisted in `secret/salt.txt` (`0600`). One salt, process-wide. Rotation is not supported, and losing or changing it invalidates every stored password hash — back it up with the database.
- `IpBanStore` — runtime-only temp-IP bans and failed-login windows (in-memory `BoundedDictionary`s, cleared on reboot). Persistent bans are `IsBanned` flags on character/account rows (§2 table); operator notes in [Connecting: webclient and telnet](09-connecting.md).
- `CreationCooldownStore` — per-source creation timestamps backing the account-creation throttle; `create` rejections with wait-and-retry come from here.
- `BoundedDictionary` — the capped map behind channel history and throttle windows: oldest entries evict past the cap, so history and rate state cannot grow without bound.

### Checkpoint write path, step by step

```text
Autosave fires (or save / DoShutdown begins)
  → DbWriteGate acquired (serializes vs reset/create/shutdown)
  → Checkpoints row marked dirty (CheckpointJournal)
  → pending world changes serialized and written in a single SQLite transaction
  → transaction commits, then in-memory save state is acknowledged
  → Checkpoints row marked clean with the save timestamp
  → gate released
```

A section failure rolls the transaction back and keeps pending changes eligible for retry. If the final clean mark fails, the error reports that the world committed. Startup reports a dirty mark so operators can investigate the previous save.

### Load path, stage by stage

```text
boot → save path resolved (ATHERIZ_SAVE_PATH wins over settings.SavePath;
         a relative path outside a game folder throws
         `Cannot determine save path: ...` — cd into the game folder,
         the one holding the game .csproj and GameSettings.cs)
  → game assemblies load first (rows convert to game types, not base kinds)
  → Objects with containment (corrupt rows skipped with a log line each)
  → torn-checkpoint check ("Torn checkpoint detected: previous save did not
    complete; world tables may be inconsistent." — boot continues, loudly)
  → map + node handlers, AtServerStart, game clock (when time is enabled)
  → IdGenerator pushed forward per loaded row (new ids never collide)
```

Order is load-bearing in one direction: game assemblies load before the world so rows convert to game types (world-first would convert every game row to its base kind with a loud log and only patch it up after), and the ticker exists before rows convert so loaded objects can register their ticks. Corrupt object rows are skipped with a per-row log line rather than aborting the boot.

### Identity, salt, and bounded state

`IdGenerator` is one in-memory counter for every new id (objects, nodes, channels). Reseed-from-high-water at load is what keeps a restarted server from reissuing an id the database already holds — id collision after restart always means the reseed did not see the row, i.e. a save-path or wipe problem, never normal operation.

`SaltProvider` holds the single static process-wide salt for password hashing, persisted in `secret/salt.txt` (`0600`, empty file treated as corrupt, never silently re-minted). Every stored hash depends on it; losing or changing it invalidates every password in the world at once. There is no rotation story — treat the salt file with the same care as the database itself (backed up with it, never hand-edited).

`BoundedDictionary` caps the structures that would otherwise grow forever: throttle windows (per-source timestamps, oldest evict) and similar rate state. Channel history has its own per-channel limit with the same effect: the caps are what make "history" and "rate state" safe to persist — unbounded growth would turn either into a disk-exhaustion vector over a long-lived game. When players ask why old channel scrollback disappears, the bound (not a bug) is the answer.

### Migration: old data, new code

The DTO version governs the engine's row format. For game subtypes, `GameObjectDtoConverter` also reads the stored type marker and passes its version to `OnLoadMigrate(int savedVersion)`. Implement this hook to transform old fields and set `PersistedTypeVersion` to the current version. Unrecognized subtype names can fall back to their base kind with a warning, and malformed rows can be skipped. See [Custom code and reload](11-custom-code-plugins.md) for a replacement type example.

File map: `src/Atheriz.Core/Persistence/AtherizDbContext.cs` + `AtherizDbContextFactory.cs` (store + path), `JsonTableLoader.cs` + `JsonOptions.cs` (boot load), `CheckpointWriter.cs` + `CheckpointJournal.cs` (save path), `DbTransactionHelper.cs` + `DbWriteGate.cs` (serialized gated transactions), `PersistedTypes.cs` + `IJsonEntity.cs` (row contracts), `WorldExport.cs` (dump path), `Converters/GameObjectDtoConverter.cs` (subtype factory), `Dto/` (9 files), `Entities/` (7 files).

---
Next: [Custom code and reload](11-custom-code-plugins.md)
