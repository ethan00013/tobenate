<div align="center">

# tobenate

**A headless Minecraft client that plays survival like a real player.**

From an empty inventory on a fresh world to the Ender Dragon, with no mods, no game client and no cheats:
a C# program that speaks the network protocol, simulates player physics tick by tick, and plans its own way through the game.

<br>

[![CI](https://github.com/ethan00013/tobenate/actions/workflows/ci.yml/badge.svg)](https://github.com/ethan00013/tobenate/actions/workflows/ci.yml)
![.NET](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
![C#](https://img.shields.io/badge/C%23-~34k_lines-239120?logo=csharp&logoColor=white)
![Minecraft](https://img.shields.io/badge/Minecraft-26.3-62B47A)
![Protocol](https://img.shields.io/badge/protocol-777-3C8527)
![License](https://img.shields.io/badge/license-PolyForm_Strict_1.0.0-lightgrey)

[Quick start](#quick-start) &nbsp;·&nbsp;
[Capabilities](#capabilities) &nbsp;·&nbsp;
[vs Mineflayer](#compared-to-mineflayer) &nbsp;·&nbsp;
[How it thinks](#how-it-thinks) &nbsp;·&nbsp;
[Fleet and war](#fleet-and-war) &nbsp;·&nbsp;
[Dashboard](#dashboard) &nbsp;·&nbsp;
[Architecture](#architecture) &nbsp;·&nbsp;
[Contributing](#contributing)

</div>

---

## Overview

<table>
<tr>
<td width="33%" valign="top">

**Plans like a player**

A cost-based planner prices every way to get an item (mine, craft, smelt, hunt, loot, bucket) in seconds, recursively and including tools. It crafts an axe before a large wood run because the numbers say it pays off.

</td>
<td width="33%" valign="top">

**Moves like a player**

Client physics ported line by line from the game: friction, step-up, sprint-jump air speed, swimming, ladders. Same packets, same cadence as the real client, so the server never flags it.

</td>
<td width="33%" valign="top">

**Finds its own way**

A* over walk, sprint, parkour, doors, ladders, dig-through, bridge, pillar, dig-down and swim moves, with local steering, a stuck watchdog and a shared failure memory.

</td>
</tr>
<tr>
<td width="33%" valign="top">

**Fights**

Melee with attack cooldowns and crits, a bow with ballistic lead, shield timing against blaze fireballs, a water-bucket clutch, and fight-or-flee decisions from an odds simulation.

</td>
<td width="33%" valign="top">

**Finishes the game**

`!end` covers iron, diamonds, the nether, blaze rods, ender pearls, eyes of ender, stronghold triangulation to within one block from 1,567 blocks away, and the dragon.

</td>
<td width="33%" valign="top">

**Works as a fleet**

Bots in one process share sightings, claim work, pool gear, keep a home with shared chests, and run a coordinated war chosen from both sides' strength.

</td>
</tr>
</table>

---

## Quick start

**Requirements:** [.NET 10 SDK](https://dotnet.microsoft.com/download) and a Minecraft **26.3** server running with `online-mode=false`.

```bat
cd bot
start.bat                                  :: build, start, open the dashboard at http://localhost:8000
run.bat                                    :: or a single bot from the console, using config.json
run.bat --host 127.0.0.1 --port 25566      :: override the server
run.bat --name steve2 --debug              :: a second bot with verbose logging
```

Type in the console to talk: a plain line is sent as chat, `/tp @s 0 80 0` runs a command, and `!pos` runs a bot command.
`@name !hunt steve` sends a line to one bot; a plain line goes to every connected bot.

### Commands

| Command | What it does |
| --- | --- |
| `!end` | From whatever it has now into the End: gear, bow, blaze rods, pearls, eyes, stronghold, portal, dragon |
| `!nether` | Stone tools, full iron, food, diamonds, obsidian, then a portal |
| `!get 64 oak_log` | Obtains anything, working out tools, crafting and smelting itself |
| `!plan iron_pickaxe` | Explains how it would get something and how long each option takes |
| `!war` | Fleet-wide war: build up, then raid and strike together |
| `!status`, `!inv`, `!stop` | Current activity, inventory, cancel everything |

The full list is in [`bot/docs/ai.md`](bot/docs/ai.md#commands-chat-or-console). Set `"autoGoal": "nether"` or `"end"` in `config.json` to start a run on join.

> [!IMPORTANT]
> The bot has no Microsoft account, so it can only join **offline-mode** servers. Switching a server with real players
> to offline mode changes their UUIDs and detaches their existing player data. Develop against a throwaway copy of the
> server. Set `ai.owners` to your own player name so nobody else can give orders; the console and the dashboard always work.
> Online-mode support (device login and packet encryption) is not implemented.

---

## Capabilities

```mermaid
flowchart LR
    A["Trees and<br/>stone tools"] --> B["Iron kit,<br/>shield, bow"] --> C["Diamonds and<br/>obsidian"] --> D["Nether portal"]
    D --> E["Fortress:<br/>blaze rods"] --> F["Warped forest:<br/>ender pearls"] --> G["Home:<br/>eyes of ender"]
    G --> H["Triangulate<br/>stronghold"] --> I["Fill the<br/>portal frame"] --> J["Crystals and<br/>the dragon"]
```

| Area | Details |
| --- | --- |
| Protocol | Full 26.3 login, configuration and play flow: known packs, keep-alive, chunk batches, code of conduct, resource packs. Packet IDs are generated from the game's registries |
| Physics | Port of `Entity`, `LivingEntity`, `Player` and `LocalPlayer`: gravity, drag, block friction, the 26.x step-up, sneak edge safety, water, lava, ladders, cobweb, speed, slowness and jump boost |
| Movement packets | Same packets and cadence as `LocalPlayer.sendPosition` |
| World | Chunk columns, paletted containers, block updates and light; collision shapes for all 35,723 block states, dumped from the real game |
| Look | Eased, speed-capped and rounded to the mouse-sensitivity step a real client produces; looks at nearby players when idle |
| Inventory | Full server sync with every item component decoded; click scripts for 2x2 and 3x3 crafting, furnaces, armor and the hotbar |
| Blocks | Breaking with vanilla timing (tool, efficiency, haste, in water, in the air), placing, using |
| Survival | Reflexes for lava, drowning, eating, armor, fight or flee, creeper escape, night shelter and fire |
| Memory | Waypoints, portals, furnace jobs, looted chests and deaths, saved per server |
| Robustness | Respawns, dimension changes, automatic reconnect, a stuck watchdog, a failure memory with exponential bans |

### Measured against vanilla

```mermaid
xychart-beta
    title "Movement speed on flat ground (blocks per second)"
    x-axis ["Walk", "Sprint", "Sprint-jump"]
    y-axis "blocks / s" 0 --> 8
    bar [4.317, 5.613, 7.2]
```

The measured speeds match vanilla's published figures.

### Tested results

| Scenario | Result |
| --- | --- |
| `!get 16 spruce_log` from nothing | 75 s (planner estimate 71 s) |
| `!get iron_pickaxe` from logs | about 1 min 40 s |
| Fresh world to stone, iron, diamonds and obsidian | under 30 min |
| Stronghold from 1,567 blocks | located within one block using two eye throws |
| Blaze rods with a bow | 4 blazes, 3 rods in 3 min |
| Ender pearls | about 20 s per enderman |
| Ender Dragon with a full kit | all crystals, including caged ones, then 200 to 0 HP in about 4 min |
| Water bucket clutch | 3 of 3 from 62 to 65 blocks |

---

## Compared to Mineflayer

[Mineflayer](https://github.com/PrismarineJS/mineflayer) is the established JavaScript library for Minecraft bots,
and the natural point of comparison. The two have different goals: Mineflayer is a general-purpose API you build your own
bot on, across many versions. tobenate is a complete autonomous player for one version.

| | tobenate | Mineflayer |
| --- | --- | --- |
| What it is | A finished autonomous player: give it a goal and it plays | A library and API: you script the behaviour |
| Language | C# on .NET 10; each bot has its own network thread and tick thread | JavaScript on Node.js |
| Minecraft versions | 26.3 only | 1.8.8 to 26.1 ([tested versions](https://github.com/PrismarineJS/mineflayer/blob/master/lib/version.js)) |
| Accounts | Offline-mode servers only | Microsoft accounts and offline mode |
| Goals and planning | Built in: cost-based planner, `!get`, `!nether`, `!end`, the dragon | Not built in; written by you, with plugins |
| Pathfinding | Built in: A* with parkour, doors, ladders, dig-through, bridging, pillaring, swimming | Separate plugin ([mineflayer-pathfinder](https://github.com/PrismarineJS/mineflayer-pathfinder)) |
| Physics | Written against the 26.x client: 26.x step-up from collider heights, supporting-block friction, matching float arithmetic and sine table, potion effects | [prismarine-physics](https://github.com/PrismarineJS/prismarine-physics), shared across all versions: fixed 0.6 step height, potion effects, fluid currents, bubble columns, slime, elytra |
| Knockback | Hits applied; explosion knockback not yet | Hits and explosion knockback applied |
| Combat | Built in: cooldowns, crits, bow lead, shield timing, fight-or-flee odds | Primitives (attack, use item); tactics written by you or plugins |
| Multiple bots | Built-in coordinator: shared sightings, claims, squads, a home, fleet-wide war | Each bot independent; coordination written by you |
| Dashboard | Built in: fleet control, plan graph, 3D world view | Separate package ([prismarine-viewer](https://github.com/PrismarineJS/prismarine-viewer)) |
| Ecosystem | New, single project | Mature: large plugin ecosystem, documentation and community |

**Choose Mineflayer** to script your own bot, support many game versions, or join online-mode servers.
**Choose tobenate** for a ready-made player on 26.3 that plans, fights and finishes the game on its own, with movement modelled on the current client.

<sub>Mineflayer details checked against its source in November 2026: `lib/version.js`, `lib/plugins/physics.js`,
`lib/plugins/entities.js` and prismarine-physics `index.js`.</sub>

---

## How it thinks

```mermaid
flowchart TB
    subgraph tick["Every tick, 20 per second"]
        direction TB
        R["Survival reflexes<br/><sub>lava, air, fight or flee, eat, armor</sub>"]
        W["Watchdog<br/><sub>2 min without progress: abort and walk away</sub>"]
        T["Current task tree"]
        R --> W --> T
    end

    T --> P{{"Planner<br/><sub>cheapest way, in seconds</sub>"}}
    P -->|mine| M["Gather"]
    P -->|craft| C["Craft"]
    P -->|smelt| S["Furnace"]
    P -->|hunt| H["Hunt"]
    P -->|bucket| B["Bucket / obsidian"]

    M & C & S & H & B --> N["Navigator, A*"]
    M & C & S & H & B --> I["Dig, place, use, melee"]
    N & I --> PH["Player physics"] --> NET["Movement packets"]

    F[("Failure memory<br/><sub>shared bans, doubling to 30 min</sub>")] -.-> P
    MEM[("World memory")] -.-> P
```

After every finished step the task plans again from the new inventory, so a broken tool, a passing cow, coal found on
the way or a death changes the plan.

<details>
<summary><b>Example: <code>!plan iron_pickaxe</code> from an empty inventory</b></summary>

```mermaid
flowchart LR
    IP["iron_pickaxe"] --> II["3 iron_ingot"]
    IP --> ST["2 stick"]
    IP --> CT["crafting_table"]
    II --> RI["3 raw_iron<br/><sub>mine iron_ore</sub>"]
    II --> FU["furnace"]
    II --> FL["fuel<br/><sub>coal or wood, whichever is cheaper</sub>"]
    RI --> SP["stone_pickaxe"]
    FU --> CB["8 cobblestone"]
    SP --> CB2["3 cobblestone"]
    CB & CB2 --> WP["wooden_pickaxe"]
    WP & ST & CT --> PL["planks from logs"]
```

Each node is priced from walk time, break time per block and the cost of the tool, recursively. The cheapest branch wins.

</details>

---

## Fleet and war

Bots in one process share a coordinator: player sightings, claims on trees, veins and mobs, squads, gear needs and
intelligence on enemy bases. `!war` replaces each bot fighting alone with one fleet-wide plan, recomputed every
second from both sides' strength.

```mermaid
stateDiagram-v2
    direction LR
    [*] --> Build
    Build --> Assault: armed >= max(3, 2 per enemy), odds >= 3.0
    Build --> Raid: enemy base found, owners away
    Build --> Defend: enemies within 40 of home, odds ours
    Assault --> Build: half of the squad down
    Raid --> Build: an owner shows up
    Defend --> Build: area clear
```

| Mode | What the bots do |
| --- | --- |
| Build | Everyone gears up to the war kit; one armed bot scouts from 26 to 44 blocks; bots fall back from fights they would lose |
| Assault | Gather out of reach, go in together, focus the most hurt target, then the least geared |
| Raid | Up to four bots empty an absent enemy's chests, furnaces and shulker boxes, and break their beds |
| Defend | Every armed bot within 160 blocks returns home to fight |

---

## Dashboard

`http://localhost:8000` serves one page with three tabs:

| Tab | Contents |
| --- | --- |
| Fleet | Create, join and remove bots; send orders to some or all of them; run hunts and follow each squad |
| Plan | Vitals and inventory with the game's own sprites, the plan as a zoomable node graph, a radar and the live log |
| World | A 3D view around the bot: the game's block models, textures and lighting, entity models, dropped items and its hand |

The Minecraft textures and models in `bot/web/mc/` are extracted from your local client jar and are not part of this
repository:

```bash
python -I bot/tools/webassets/extract_textures.py work/mc26.3/client.jar work/mc26.3/server-26.3.jar work/mc26.3/src bot/web
python -I bot/tools/webassets/extract_models.py   work/mc26.3/client.jar work/mc26.3/src bot/web
# entity models: compile and run bot/tools/webassets/EntityModels.java against client.jar and the server libraries
```

---

## Configuration

`bot/config.json`:

| Section | Keys |
| --- | --- |
| Connection | `host`, `port`, `username`, `language`, `viewDistance`, `debug`, `autoReconnect`, `reconnectDelaySeconds` |
| `behaviors` | `lookAtNearestPlayer`, `lookRange`, `greetPlayers`, `chatCommands` |
| `spawnProtection` | The server's spawn-protection radius (default 16; it is never sent, the bot widens it when refused) |
| `ai` | `enabled`, `autoGoal` (`end` / `nether`), `owners`, `announce`, `chatty`, `debug`, `gearProfile` (`safe` / `fast`) |
| `look` | `maxDegreesPerTick`, `smoothing`, `mouseSensitivity` |

**State.** The fleet list, intel, home, server settings, the bots' memory (`memory/<server>_<port>_<name>.json`, the
map, markers, timelines) and daily logs are kept in `bot/state/`, outside the build output, so `dotnet clean` never
wipes the fleet. Override it with `--state <dir>` or `TOBENATE_STATE`. `start.bat` starts fresh each time and moves the
previous run's memory to `state/memory.last`; use `run.bat --open` to keep it.

---

## Architecture

```mermaid
flowchart LR
    subgraph NT["Network thread"]
        TCP["TCP and zlib"] --> DEC["Frame decode<br/>and chunk parse"]
    end
    subgraph TT["Tick thread, 20 tps"]
        Q["Play packet queue"] --> PH2["PlayHandler"]
        PH2 --> BR["Brain and behaviours"]
        BR --> LK["Look"] --> PHY["Physics"] --> MS["Movement sender"]
        MS --> INV["Inventory scripts"] --> CH["Chat outbox"]
    end
    subgraph WS["Web server"]
        API["REST and snapshots"] --> UI["Dashboard, three.js"]
    end
    DEC --> Q
    BR <--> CO[("Coordinator<br/>shared by all bots")]
    TT -. snapshots .-> API
```

Everything was written against the decompiled 26.3 game code (unobfuscated since 26.1). Protocol details that are easy
to get wrong are listed in [`bot/docs/architecture.md`](bot/docs/architecture.md).

### Codebase

```mermaid
pie showData
    title Lines of code by area
    "AI tasks" : 6578
    "Web dashboard (JS, HTML, CSS)" : 5158
    "Fleet, coordinator, server control" : 4413
    "AI brain, planner, goals, memory" : 4044
    "World, data, items, inventory" : 3105
    "Pathing" : 2672
    "Core, config, util, chat" : 2392
    "War" : 2330
    "Survival reflexes" : 2177
    "Networking and NBT" : 2176
    "PvP" : 1951
    "Interaction" : 1117
    "Web server (C#)" : 1053
    "Physics" : 827
```

<details>
<summary><b>Repository layout</b></summary>

```
bot/
  src/
    core/        bot (composition root and game tick), tick loop, protocol state
    net/         TCP framing, compression, packet IO, handlers per protocol state
    nbt/, text/  network NBT and chat components
    world/       block registry, chunk columns, level queries, block index
    entities/    tracked entities, tab list
    physics/     player body, input, physics engine, movement sender
    pathing/     path context, moves, A*, goals, navigator, steering
    interact/    digging, placing, item use, melee, hotbar, raycast, ballistics
    inventory/   synced inventory, containers, click scripts
    items/       item stacks and data component decoding
    data/        game knowledge loader (items, blocks, recipes, tags, loot)
    ai/          brain, planner, tasks, survival, pvp, war, goals, memory
    behaviors/   look controller, greeter, chat commands
    manage/      multi-bot manager, coordinator, atlas map, server control, RCON
    web/         dashboard HTTP server and snapshots
  web/           dashboard frontend
  data/          game data dumped from the real game
  tests/         xUnit tests
  tools/         decompiler, packet ID generator, data dumps, scenario harness
  docs/          architecture, AI, protocol reference, scenario tests
```

</details>

---

## Testing

```bash
dotnet test bot/tests/tobenate.tests.csproj        # unit tests: fight odds and fleet coordination
python -I bot/tools/scenarios/run.py --list        # live scenario tests against a disposable server
```

The scenario harness starts its own vanilla server in `work/scenario`, builds an arena over RCON and checks that the
bot survives known-dangerous situations. See [`bot/docs/scenarios.md`](bot/docs/scenarios.md).

To test by hand against a throwaway server:

```bash
cd work/testserver
tail -f /dev/null | java -Xmx3G -jar server.jar nogui      # keep stdin open, or the server stops after "Done"
RCON_PROPERTIES=work/testserver/server.properties python -I bot/tools/dev/rcon.py "op tobenate"
bot/run.bat --port 25566
```

Console-only debug commands: `!inv`, `!around`, `!navtrace`, `!find <block>`, `!dig x y z`, `!place x y z`,
`!use x y z`, `!craft <item> [n]`, `!trace`.

---

## Known limitations

- Offline-mode servers only.
- Not simulated: fluid currents, bubble columns, slime and bed bounce, elytra, flying, vehicles, entity-to-entity collision, the world border.
- A non-op bot cannot break or place blocks inside the server's spawn protection.
- A full uninterrupted `!end` run has not completed yet. Every stage has been tested on its own.
- Dimension heights assume vanilla (overworld -64 to 320, nether and end 0 to 256).
- No trading, piglin bartering or brewing.

---

## Documentation

| Document | Contents |
| --- | --- |
| [`bot/docs/ai.md`](bot/docs/ai.md) | The survival AI: planner, failure memory, progression, end run, dragon, fleet, war, commands |
| [`bot/docs/architecture.md`](bot/docs/architecture.md) | Threads, the game tick, 26.3 protocol notes, physics, world data |
| [`bot/docs/reference.md`](bot/docs/reference.md) | Where each behaviour was checked in the decompiled game source |
| [`bot/docs/scenarios.md`](bot/docs/scenarios.md) | The live scenario and war test suites |
| [`CONTRIBUTING.md`](CONTRIBUTING.md) | How to contribute, for people and for AI agents |

---

## Contributing

Contributions are welcome through forks and pull requests. Read [`CONTRIBUTING.md`](CONTRIBUTING.md) first; it
covers setup, coding conventions, issue and pull request rules, and a section for AI coding agents.

## License

[PolyForm Strict License 1.0.0](https://polyformproject.org/licenses/strict/1.0.0). The code is source-available,
not open source: you may use it for noncommercial purposes, but you may not distribute it or publish modified versions.
Forking on GitHub and changing your fork to send pull requests is explicitly permitted; see
[`CONTRIBUTING.md`](CONTRIBUTING.md#license-and-contributions). Full terms are in [`LICENSE`](LICENSE).

<div align="center">
<br>
<sub>Not affiliated with, endorsed by or associated with Mojang Studios or Microsoft. Minecraft is a trademark of Mojang Synergies AB.</sub>
</div>
