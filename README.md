<div align="center">

# ⛏️ tobenate

### A headless Minecraft client that plays survival like a real player

From an empty inventory on a fresh world to killing the Ender Dragon, with no mods, no cheats and no game client.
Just a C# program that speaks the protocol, simulates the physics tick by tick, and thinks.

<br>

![.NET](https://img.shields.io/badge/.NET-10-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)
![C#](https://img.shields.io/badge/C%23-~34k_lines-239120?style=for-the-badge&logo=csharp&logoColor=white)
![Minecraft](https://img.shields.io/badge/Minecraft-26.3-62B47A?style=for-the-badge&logo=minecraft&logoColor=white)
![Protocol](https://img.shields.io/badge/protocol-777-3C8527?style=for-the-badge)
![three.js](https://img.shields.io/badge/dashboard-three.js-000000?style=for-the-badge&logo=threedotjs&logoColor=white)

![status](https://img.shields.io/badge/status-private_%C2%B7_active-orange?style=flat-square)
![server](https://img.shields.io/badge/server-offline--mode_only-lightgrey?style=flat-square)
![dragon](https://img.shields.io/badge/ender_dragon-killed_%E2%9C%94-8A2BE2?style=flat-square)

<br>

[**Quick start**](#-quick-start) · [**What it does**](#-what-it-does) · [**How it thinks**](#-how-it-thinks) · [**The fleet**](#%EF%B8%8F-the-fleet--war) · [**Dashboard**](#%EF%B8%8F-dashboard) · [**Docs**](#-docs)

</div>

---

## ✨ Highlights

<table>
<tr>
<td width="33%" valign="top">

### 🧠 Plans like a player
A cost-based planner prices every way to get an item (mine, craft, smelt, hunt, loot, bucket) in **seconds**, recursively, tools included. It crafts an axe before a big wood run because the math says so.

</td>
<td width="33%" valign="top">

### 🏃 Moves like a player
The client physics is ported line by line: friction, step-up, sprint-jump air speed, swimming, ladders. It uses the same packets at the same rate as the real client, so the server never flags it.

</td>
<td width="33%" valign="top">

### 🗺️ Finds its own way
A* over walk, sprint, parkour, doors, ladders, dig-through, bridge, pillar, dig-down and swim moves. Local steering avoids crowds and hazards, and a watchdog walks it away from anything it gets stuck on.

</td>
</tr>
<tr>
<td width="33%" valign="top">

### ⚔️ Fights
Melee with attack cooldowns and crits, a bow with ballistic lead, shield timing against blaze fireballs, a water-bucket clutch saved **3 of 3** from 62–65 block falls, and fight-or-flee odds simulation.

</td>
<td width="33%" valign="top">

### 🐉 Beats the game
`!end` goes from nothing to iron, diamonds, the nether, blaze rods, pearls, eyes of ender, stronghold triangulation (**±1 block from 1,567 away**) and the dragon.

</td>
<td width="33%" valign="top">

### 🤝 Works as a fleet
Many bots in one process share sightings, claim work, pool gear, build a home with shared chests, and run a coordinated war of raids, sieges and focus fire, picked by strength odds.

</td>
</tr>
</table>

---

## 🚀 Quick start

> **Requirements:** [.NET 10 SDK](https://dotnet.microsoft.com/download) and a Minecraft **26.3** server with `online-mode=false`

```bat
cd bot
start.bat                                  :: builds, starts, opens the dashboard at http://localhost:8000
run.bat --host 127.0.0.1 --port 25566      :: or a single bot from the console
run.bat --name steve2 --debug              :: a second bot with verbose logging
```

Fleet list, intel, memory and logs are kept in `bot/state/`, and tests run with `dotnet test bot/tests/tobenate.tests.csproj`.

Then give it work from in-game chat or the console:

| Command | What happens |
| --- | --- |
| `!end` | From whatever it has now into the End: gear, bow, blaze rods, pearls, eyes, stronghold, portal, dragon |
| `!nether` | Tools, full iron, food, diamonds, obsidian, then a portal |
| `!get 64 oak_log` | Get anything. It works out the tools, crafting and smelting on its own |
| `!plan iron_pickaxe` | Explains how it would get something and how long each option takes |
| `!war` | The whole fleet goes to war: build up, then raid and strike together |
| `!status` · `!inv` · `!stop` | What it's doing or carrying, or cancel everything |

> [!WARNING]
> The bot has no Microsoft account, so it only joins **offline-mode** servers. Switching a server with real players to
> offline mode changes their UUIDs. Use a throwaway copy of the server, and set `ai.owners` in `config.json` so that
> only you can give orders.

---

## 🎯 What it does

```mermaid
journey
    title !end on a fresh world
    section Overworld
      Punch trees, stone tools: 5: Bot
      Iron kit + shield + bow: 4: Bot
      Diamonds + obsidian: 3: Bot
      Build and light portal: 4: Bot
    section Nether
      Find fortress: 3: Bot
      Blaze rods (bow + bunker): 4: Bot
      Ender pearls (warped forest): 4: Bot
    section Back home
      Craft eyes of ender: 5: Bot
      Triangulate stronghold: 5: Bot
      Dig down, fill frames: 4: Bot
    section The End
      Shoot crystals: 4: Bot
      Kill the dragon: 3: Bot
```

<details>
<summary><b>Full feature list</b></summary>

| Area | Details |
| --- | --- |
| **Protocol** | Full 26.3 login → configuration → play flow: known packs, keep-alive, chunk batches, code of conduct, resource packs. Packet IDs are generated from the game's registries, never typed by hand |
| **Physics** | Port of `Entity` / `LivingEntity` / `Player` / `LocalPlayer`: gravity, drag, block friction, the 26.x step-up, sneak edge safety, water, lava, ladders, cobweb, speed / slowness / jump boost |
| **World** | Chunk columns, paletted containers, block updates, light; collision shapes for all **35,723** block states dumped from the real game |
| **Inventory** | Full server sync (every item component decoded), click scripts for 2×2 / 3×3 crafting, furnaces, armor and the hotbar |
| **Blocks** | Breaking with vanilla timing (tool, efficiency, haste, in water, in the air), placing, using |
| **Look** | Eased, speed-capped, and rounded to the mouse-sensitivity step a real client produces |
| **Survival** | Reflexes for lava, drowning, eating, armor, fight / flee, creeper escape, night shelter, and putting out fire |
| **Memory** | Waypoints, portals, furnace jobs, looted chests and deaths, persisted per server |
| **Robustness** | Respawn, dimension changes, auto-reconnect, a stuck watchdog, and a failure memory with exponential bans |

</details>

### Measured against vanilla

Checked on a flat platform against vanilla's published movement speeds:

```mermaid
xychart-beta
    title "Movement speed (blocks / second)"
    x-axis ["Walk", "Sprint", "Sprint-jump"]
    y-axis "blocks/s" 0 --> 8
    bar [4.317, 5.613, 7.2]
```

---

## 🧠 How it thinks

```mermaid
flowchart TB
    subgraph tick["Every tick (20 tps)"]
        direction TB
        R["🛡️ Survival reflexes<br/><sub>lava · air · fight/flee · eat · armor</sub>"]
        W["⏱️ Watchdog<br/><sub>2 min without progress → abort + walk away</sub>"]
        T["📋 Current task tree"]
        R --> W --> T
    end

    T --> P{{"🧮 Planner<br/><sub>cheapest way, in seconds</sub>"}}
    P -->|mine| M["⛏️ GatherTask"]
    P -->|craft| C["🪵 CraftTask"]
    P -->|smelt| S["🔥 Furnace tasks"]
    P -->|hunt| H["🐄 Hunt / Herd"]
    P -->|bucket| B["🪣 Bucket / Obsidian"]

    M & C & S & H & B --> N["🗺️ Navigator · A*"]
    M & C & S & H & B --> I["✋ Dig · Place · Use · Melee"]
    N & I --> PH["⚙️ Player physics"] --> NET["📡 Movement packets"]

    F[("🧷 Failure memory<br/><sub>shared bans, doubling to 30 min</sub>")] -.-> P
    MEM[("💾 World memory")] -.-> P
```

After every finished step the task **plans again from the new inventory**, so a tool breaking, a cow wandering by,
coal found on the way or a death changes the plan.

<details>
<summary><b>Example: <code>!plan iron_pickaxe</code> from nothing</b></summary>

```mermaid
flowchart LR
    IP["iron_pickaxe"] --> II["3× iron_ingot"]
    IP --> ST["2× stick"]
    IP --> CT["crafting_table"]
    II --> RI["3× raw_iron<br/><sub>mine iron_ore</sub>"]
    II --> FU["furnace"]
    II --> FL["fuel<br/><sub>coal or wood, whichever is cheaper</sub>"]
    RI --> SP["stone_pickaxe"]
    FU --> CB["8× cobblestone"]
    SP --> CB2["3× cobblestone"]
    CB & CB2 --> WP["wooden_pickaxe"]
    WP & ST & CT --> PL["planks ← logs"]
```

Each node is priced (walk + break time × blocks + tool cost, recursively), and the cheapest branch wins.

</details>

---

## ⚔️ The fleet & war

Bots in one process share a **coordinator**: player sightings, claims on trees, veins and mobs, squads, gear needs and intel on enemy bases.
`!war` replaces each bot fighting alone with one fleet-wide plan, recomputed every second from both sides' strength.

```mermaid
stateDiagram-v2
    direction LR
    [*] --> Build
    Build --> Assault: armed ≥ max(3, 2/enemy)<br/>and odds ≥ 3.0
    Build --> Raid: enemy base found,<br/>owners away
    Build --> Defend: enemies within 40<br/>of home, odds ours
    Assault --> Build: half of us down
    Raid --> Build: owner shows up
    Defend --> Build: area clear
    note right of Build
        everyone gets full iron, a sword, an axe, a shield and food;
        fights only odds it clearly wins
    end note
```

| Mode | What the bots do |
| --- | --- |
| 🔨 **Build** | Everyone gears up to the war kit, one armed bot scouts from 26–44 blocks, and they fall back from fights they'd lose |
| ⚔️ **Assault** | Gather out of reach, go in together, focus fire on the most hurt, then the least geared |
| 💰 **Raid** | Up to 4 bots empty an absent enemy's chests, furnaces and shulkers, and break their beds |
| 🛡️ **Defend** | Every armed bot within 160 blocks comes home to fight |

---

## 🖥️ Dashboard

`http://localhost:8000` is one page with three tabs:

| Tab | |
| --- | --- |
| **Fleet** | Create, join and remove bots; send orders to some or all of them; run hunts and see each squad |
| **Plan** | Vitals and inventory with the game's own sprites, the plan as a zoomable node sheet, a radar and the live log |
| **World** | A 3D view around the bot using the game's block models, textures and lighting, entity models, dropped items and its hand |

---

## 🏗️ Architecture

```mermaid
flowchart LR
    subgraph NT["Network thread"]
        TCP["TCP + zlib"] --> DEC["frame decode<br/>+ chunk parse"]
    end
    subgraph TT["Tick thread · 20 tps"]
        Q["play packet queue"] --> PH2["PlayHandler"]
        PH2 --> BR["Brain + behaviours"]
        BR --> LK["Look"] --> PHY["Physics"] --> MS["MovementSender"]
        MS --> INV["Inventory scripts"] --> CH["Chat outbox"]
    end
    subgraph WS["Web server"]
        API["REST + snapshots"] --> UI["Dashboard<br/>three.js"]
    end
    DEC --> Q
    BR <--> CO[("Coordinator<br/>shared by all bots")]
    TT -. snapshots .-> API
```

### Codebase

```mermaid
pie showData
    title Lines of code by area
    "AI tasks" : 6578
    "AI brain / planner / goals / memory" : 4044
    "Manage / coordinator / server control" : 4413
    "Web dashboard (JS/HTML/CSS)" : 5158
    "World / data / items / inventory" : 3105
    "Pathing" : 2672
    "War" : 2330
    "Core / config / util / chat" : 2392
    "Survival reflexes" : 2177
    "Networking + NBT" : 2176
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
    core/        bot (composition root + tick), tick loop, protocol state
    net/         tcp framing, compression, packet io, handlers per state
    world/       block registry, chunk columns, level queries, block index
    physics/     player body, input, physics engine, movement sender
    pathing/     path context, moves, A*, goals, navigator, steering
    interact/    digging, placing, item use, melee, hotbar, raycast, ballistics
    inventory/   synced inventory, containers, click scripts
    ai/          brain, planner, tasks, survival, pvp, war, goals, memory
    manage/      multi-bot manager, coordinator, atlas map, server control, rcon
    web/         dashboard http server and snapshots
  web/           dashboard frontend (fleet, plan, map, 3D world)
  data/          game knowledge dumped from the real game (blocks, recipes, loot, tags)
  tools/         decompile, packet id generation, data dumps, scenario test harness
  docs/          architecture, ai, protocol reference
```

</details>

---

## 🧪 Tested

| Scenario | Result |
| --- | --- |
| `!get 16 spruce_log` from nothing | **75 s** (the planner estimated 71 s) |
| `!get iron_pickaxe` from logs | **~1 min 40 s** |
| Fresh world → stone → iron → diamonds → obsidian | **< 30 min** |
| Stronghold from 1,567 blocks | Located **within 1 block** with two eye throws |
| Blaze rods with a bow | 4 blazes / 3 rods in **3 min** |
| Ender pearls | **~20 s** per enderman |
| Ender Dragon (full kit) | 7 crystals including caged ones, then dragon **200 → 0 in ~4 min** |
| Water bucket clutch | **3 / 3** from 62–65 blocks |

---

## 📚 Docs

| | |
| --- | --- |
| [`bot/README.md`](bot/README.md) | Running, config, console commands, the throwaway test server |
| [`bot/docs/ai.md`](bot/docs/ai.md) | The survival AI in depth: planner, failure memory, progression, end run, dragon, fleet, war |
| [`bot/docs/architecture.md`](bot/docs/architecture.md) | Threads, the tick, protocol gotchas for 26.3, physics, world data |
| [`bot/docs/reference.md`](bot/docs/reference.md) | Where everything was checked in the decompiled game source |

<div align="center">
<br>
<sub>Written against the decompiled 26.3 game code (unobfuscated since 26.1). Not affiliated with Mojang or Microsoft.</sub>
</div>
