# tobenate

a headless minecraft **26.3** (protocol 777) client written in c# that behaves like a real player: it joins a server,
simulates the player physics tick for tick, and plays survival on its own. it plans how to get items (which tools
pay off, what to craft and smelt), mines, crafts, smelts, hunts, fights, eats, remembers places and can go from an empty
inventory to the nether with iron armor and tools (`!nether`). see [docs/ai.md](docs/ai.md).

everything in it was written against the decompiled 26.3 game code (unobfuscated since 26.1), see
[docs/reference.md](docs/reference.md).

## run it

requirements: .net 10 sdk, a 26.3 server in **offline mode** (see below).

```
run.bat                                 # uses config.json
run.bat --host 127.0.0.1 --port 25566   # override
run.bat --name steve2 --debug           # second bot with verbose logging
```

type in the console to talk: a plain line is sent as chat, `/tp @s 0 80 0` runs a command, `!pos` runs a bot command.

give it work from chat or the console:

```
!war  (or !hunt all)    the fleet's war on every player who is not one of us: a home with shared chests and beds,
                        full iron for everyone, then raids on their base and strikes together when strong enough
!end                    from whatever it has now into the end (gear, bow, blaze rods, pearls, eyes, stronghold, portal)
!nether                 from whatever it has now to the nether (tools, iron armor, food, diamonds, obsidian, portal)
!get 64 oak_log         obtain anything; it works out tools / crafting / smelting itself
!plan iron_pickaxe      explain how it would get something and how long each option takes
!status  !inv  !stop    what it is doing / carrying, cancel everything
```

full list in [docs/ai.md](docs/ai.md). set `"autoGoal": "nether"` in `config.json` to start the run on join.

### the server must be offline mode

the bot has no microsoft account, so it can only join with `online-mode=false` in `server.properties`.
**changing that on a server with real players changes their uuids** (offline uuids differ from account uuids), which makes
existing player data (inventory, advancements) stop matching. for that reason the repo was developed against a throwaway
copy of the server (`work/testserver`, port 25566). if your server uses a whitelist, run `whitelist add tobenate`.
online-mode support (microsoft device login + packet encryption) is not implemented.

## what it does

| feature | notes |
| --- | --- |
| login / configuration / play | full 26.3 flow incl. known packs, keep-alive, chunk batches, code of conduct, resource packs |
| player physics | ported from `Entity`, `LivingEntity`, `Player`, `LocalPlayer`: gravity, drag, block friction, step up, sneak edge safety, jumping, sprinting, water, lava, ladders, cobweb |
| movement packets | same packets, same cadence as `LocalPlayer.sendPosition` (the server never flags it) |
| world | chunk columns, block updates; collision shapes come from the real game (`data/blocks.json`) |
| look | eased, speed capped, quantised to the mouse-sensitivity step a real client produces; looks at nearby players when idle |
| chat | send/receive, greets joining players, `!help !pos !players !ping` plus the ai commands (`!nether`, `!get`, ...) |
| robustness | respawns after death, handles dimension changes, reconnects after disconnects |
| inventory | full server sync (item components decoded), click scripts: 2x2 / 3x3 crafting, furnaces, armor, hotbar |
| blocks | breaking with vanilla timing (tool, efficiency, haste, in water, in air), placing, using blocks |
| pathfinding | A* with walking, sprinting, jumping, falling, digging through, bridging, pillaring, digging down, swimming |
| survival ai | planner + tasks + reflexes (combat, eating, lava, drowning), world memory - [docs/ai.md](docs/ai.md) |

measured on a flat platform against vanilla's published speeds: walk 4.317 b/s, sprint 5.613 b/s, sprint-jump ~7.2 b/s.

## dashboard

http://localhost:8000 is one page with three tabs. **Fleet** (`/fleet`) makes, joins and removes bots, sends orders to
the selected ones (or all), and runs hunts: pick players, and the bots split up over them (see "the fleet" in
[docs/ai.md](docs/ai.md)); it shows each target's squad, who is going in and who is taking a turn to eat or gear up.
**Plan** and **World** (`/b/<bot>/plan`, `/b/<bot>/world/eyes`) show one bot, picked in the bar at the top: vitals and inventory with the game's own sprites, the plan
as a zoomable node sheet, a radar and the log, and a 3D **World** view of the blocks around it (the game's block
models, textures and lighting, mobs from the game's entity models, dropped items, its hand and the block it breaks).
the page is `web/`, served by `src/web/` (snapshots are taken on the tick thread; the block box only while the World
tab is open, and only sent again when it changed). port and box size are in `src/constants.cs`.

the minecraft pictures and models in `web/mc/` are extracted from the local client jar (for your own use only):

    python -I tools/webassets/extract_textures.py work/mc26.3/client.jar work/mc26.3/server-26.3.jar work/mc26.3/src bot/web
    # entity models: compile and run tools/webassets/EntityModels.java against client.jar + the server libraries
    #   -> bot/web/mc/entities.json
    python -I tools/webassets/extract_models.py work/mc26.3/client.jar work/mc26.3/src bot/web

## config.json

```
host, port, username (tobenate), language, viewDistance, debug, autoReconnect, reconnectDelaySeconds
behaviors: lookAtNearestPlayer, lookRange, greetPlayers, chatCommands
spawnProtection: the server's spawn-protection radius (default 16; it is never sent, the bot widens it when refused)
ai:        enabled, autoGoal ("end" / "nether" = start the run on join), owners (who may give commands), announce, chatty, debug
look:      maxDegreesPerTick, smoothing, mouseSensitivity
```

## where state is kept

the fleet list, intel, home, server settings, the bots' memory (`memory/<server>_<port>_<name>.json`, the map, markers,
timelines) and the daily logs live in **`bot/state/`** (gitignored), not in the build output, so `dotnet clean` or a
deleted `bin/` no longer wipes the fleet. override it with `--state <dir>` or the `TOBENATE_STATE` environment variable.
the first run of this build copies what an older build kept in `bin/Release/net10.0` (the old copy is left in place).
the scenario harness gives every test server its own state folder.

## tests

```
dotnet test tests/tobenate.tests.csproj     # xunit: fight odds and the fleet coordinator's pure logic
```

## layout

```
src/
  program.cs            entry point, console -> chat
  core/                 bot (composition root + game tick), tick loop, protocol state
  config/               config.json model
  net/
    connection.cs       tcp framing + zlib compression, read thread
    io/                 packetreader / packetwriter (big endian, varints, uuids)
    protocol/           packetids.cs  (generated from the game's registries)
    packets/            outgoing packets per state: handshake, login, configuration, play
    handlers/           incoming packets per state: login, configuration, play
  nbt/                  network nbt reader (chat components)
  text/                 component -> plain text
  world/                block registry, chunk columns, level (collision / fluid queries)
  entities/             tracked entities, tab list, nearest player lookup
  physics/              player body, input, physics engine, movement sender
  behaviors/            ibehavior + look controller, look-at-nearest, greeter, chat commands
  chat/                 chat manager (outbox, ack window)
  util/                 vec3, aabb, mth (vanilla sin/cos table), logger
  ai/                   brain, planner, tasks, survival reflexes, goals (nether run), memory, chat commands
  interact/             digging, placing, item use, melee, hotbar, raycast, mining speed
  inventory/            player inventory, open containers, click scripts (crafting / furnace)
  items/                item stacks + network component decoding
  pathing/              path context, moves, A*, goals, navigator (path execution)
    steering/           local heading picker (proximity / clearance / corridor / crowd scores)
  data/                 game knowledge loader (items, blocks, recipes, tags, loot)
data/blocks.json        every block state's collision shape, friction, fluid (dumped from the game)
data/game.json, recipes.json, tags.json, loot.json   game knowledge (tools/gamedump)
data/lang.json          the game's english for chat / death messages (tools/lang/extract_lang.py)
tools/
  decompile/            download + vineflower decompile of any version
  genids/               regenerate packetids.cs / docs/packet_ids.txt from the decompiled source
  blockdump/            java tool that dumps data/blocks.json from the real game classes
  lang/                 python -I tools/lang/extract_lang.py work/mc26.3/client.jar bot/data  (en_us -> data/lang.json)
  gamedump/             java + python tools that dump items/blocks/entities, recipes, tags and loot tables
  dev/rcon.py           tiny rcon client used for testing
docs/                   architecture, reference, generated packet id table
```

more: [docs/architecture.md](docs/architecture.md)

## known limitations

* offline mode only (see above).
* not simulated: fluid current pushing, bubble columns, slime/bed bounce, elytra, flying, vehicles, entity-vs-entity collision,
  world border.
* spawn protection: a non-op bot cannot break or place blocks near world spawn (`spawn-protection` in server.properties).
* the ai has been tested on peaceful: every stage of the nether run worked, but fights with hostile mobs and nights on
  normal difficulty have not been exercised yet. see the limits in [docs/ai.md](docs/ai.md).

## testing against the throwaway server

```
cd work/testserver
tail -f /dev/null | java -Xmx3G -jar server.jar nogui     # keep stdin open, or the server stops right after "Done"
RCON_PROPERTIES=work/testserver/server.properties python tools/dev/rcon.py "op tobenate"   # password from server.properties
run.bat --port 25566
```

console-only debug commands: `!inv` (slots), `!around` (blocks around the feet), `!navtrace` (log every path step),
`!find <block>`, `!dig x y z`, `!place x y z`, `!use x y z`, `!craft <item> [n]`, `!trace` (inventory clicks).
* dimension height assumes the vanilla dimensions (overworld -64..320, nether/end 0..256).
