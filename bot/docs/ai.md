# the survival ai

the bot can play survival on its own: from an empty inventory on a new world all the way into the end (`!end`), to
the nether with iron armor, iron tools, food and spare resources (`!nether`), or any smaller job (`!get 64 oak_log`).

## layers

```
brain (src/ai/brain.cs)                 every tick: reflexes first, then the current task
 |- survival reflexes (ai/survival)     lava, air, fight / flee mobs, eat, wear armor, drop junk
 |- watchdog (ai/watchdog.cs)           no progress for 2 min: give up on the stuck step, walk away
 |- failure memory (ai/memory/failures.cs)  what failed lately, shared by every task
 |- tasks (ai/tasks)                    obtain, gather, mine, craft, smelt, hunt, explore, buckets, obsidian, portal
 |   '- planner (ai/planning)           how to get an item and how long each way takes
 '- memory (ai/memory)                  places, utility blocks, furnace jobs, deaths -> memory/<server>.json
navigator + pathfinder (src/pathing)    A* with walk / jump gaps / doors / ladders / dig / bridge / pillar / swim moves
interaction (src/interact)              digging (vanilla timing), placing, item use, melee, hotbar management
inventory (src/inventory)               server synced inventory + click scripts (crafting grids, furnaces, armor)
game knowledge (src/data)               items, blocks, recipes, tags, loot tables dumped from the real game
```

## how it reasons

`!plan <item> [n]` shows it. the planner (`ai/planning/planner.cs`) estimates seconds for every way to get an item:

* **have it** - nothing to do
* **mine** - which natural blocks drop it (loot tables), where it has seen them (block index), how long the walk or tunnel
  is, and for every tool of the right kind (hand, wood, stone, copper, iron, diamond): time to obtain the tool (planned
  recursively) + break time per block x blocks, with enough copies for the durability. this is what makes it craft
  axes before cutting a lot of wood, and decide it is not worth it for a few logs
* **craft** - ingredients (cheapest alternative of each tag, e.g. whichever planks are closest), a crafting table if
  the recipe needs one and none is near
* **smelt** - input, fuel (coal or any wood, whichever is cheapest), a furnace
* **hunt** - mobs whose loot has the item, how many kills are expected, whether any are around
* **buckets / obsidian** - fill a bucket from a source block; pour water on still lava and mine the obsidian

after every finished step the task plans again from the new inventory, so it adapts: a tool breaks, a cow walks by,
it finds coal on the way, it dies and starts over.

## when things go wrong: the failure memory and the watchdog

two shared systems keep it out of loops (the 4 hour test log had a furnace placed into water for 13 minutes, the same
six cows chased up a cliff for 16, obsidian "mined" underwater for 5):

* **failure memory** (`brain.Failures`, `ai/memory/failures.cs`). everything that gives up on something notes it there:
  a block it could not reach (10 min ban), an animal it could not catch, a spot where nothing could be placed, a plan
  step (`Obtain:<item>:<method>`) or a goal's step (`Kit:`, `Chore:`, `EndRun:`). every task that would pick the same
  thing asks first. each new failure of a key doubles its ban (up to 30 min); failures older than 20 min are forgotten.
  place-like keys are per 16 block area, so walking away is enough to try again. goal steps use three strikes, then a
  rest (90 s for passing reasons like night or mobs, 3 min otherwise). the end run rests instead of giving up.
* **watchdog** (`ai/watchdog.cs`). progress is moving 8 blocks from where the last progress was, or gaining something
  worth carrying. two minutes of neither while a task runs (and no fight): every task in the chain is noted as failed in
  this area, the stuck part is aborted (`BotTask.Abort`, its parent plans again), and the bot walks away 24 blocks (48,
  then 96 if it happens again within 10 min). tasks that are meant to stand still say so (`BotTask.Patient`: waiting
  for a furnace, holding the blaze post, the dragon, the arena, lying in bed).

## progression: what it needs and in what order

`ai/goals/progression.cs` is what a player knows about gearing up, shared by every long task:

* the kits in order: stone (pickaxe, sword, axe) -> iron (pickaxe, sword, full armor, shield, bucket; no iron axe or shovel; `ai.gearProfile: "fast"` skips the helmet and boots) -> what the portal needs
  (flint and steel, diamond pickaxe, water bucket, 10 obsidian) -> supplies (cobblestone, coal, spare iron)
* a better tier covers a worse one (an iron sword counts as "stone_sword"), worn armor counts, worn out tools do not,
  a water bucket is a bucket, obsidian already in our portal frame counts
* what each piece costs in iron / diamonds (to mine it all in one batch) and what must come first (no diamond hunting
  with a stone pickaxe, no iron gear before a stone sword: it is never wandering about unarmed)
* `WithPrerequisites`: asking for an iron sword with nothing means stone pickaxe and sword first

`KitTask` (`ai/goals/kittask.cs`) gets such a list: each round the next sensible unmet item, underground work first at
night, iron / diamonds batched, a requirement that fails three times skipped. `Upkeep` runs between its steps: food
when hungry with little in the bag (searching), cook raw meat when there is a furnace or the stone for one, top up
from animals that are right here, replace a pickaxe or sword before it breaks. a chore that keeps failing rests for
three minutes so it cannot stall the goal. the nether run, the end run, gearing up for a fight and hunting everyone all
use these.

## spending less time (efficiency, not yet tested in a full run)

* **timeline** (`ai/timeline.cs`): every task's start / end with its own time (children not counted), run and kit
  stage changes, path replans, failures with reasons, deaths, ticks stood still waiting for a path search, and each
  obtain step's real seconds against the planner's estimate. appended to `memory/timeline-<server>.jsonl`; `!timeline`
  prints the top time sinks of the session
* **next leg while walking**: once a partial path is 70% walked (or 15 steps from its end) the navigator plans the next
  leg from that path's end, a few ms a tick, and carries straight on when it gets there (dropped on a replan, a new
  goal, going off path). leg ends that got no closer to the goal are dead ends: later searches of that trip pay a
  little for cells within 6 blocks of them. plain walks on land are costed at sprint speed when sprinting is allowed;
  danger per cell is cached for a search, the node tables are sized up front
* **whole kit first**: `KitTask` sums the logs, cobblestone and coal (coal only when some is in sight) the rest of its
  list takes (from the crafting recipes) and gets each in one trip (logs at most 40, cobble 80). the planner counts
  the walk once when several sub plans mine the same blocks
* **overlapped smelting**: raw iron in the bag, coal, and a furnace right here (or one in the bag): it goes in and the
  mining carries on; obtain steps plan only what is not cooking already, and a big batch's cook time counts at 30%. a
  lava bucket we carry is used as fuel for 16+ items (the empty bucket is taken back out)
* **calibration**: each finished mine / hunt / craft / smelt step's real time over the estimate moves a factor per
  step kind ("Mine:iron_ore", also "Mine" in general; 0.5-2.5, smoothed) kept in the memory file; the planner
  multiplies its estimates by it
* **coverage map** (`ai/tasks/explorecoverage.cs`): chunks scanned (block index) and chunks visited on foot, per
  dimension. ore exploring tunnels in a straight line at the ore level toward the nearest never-loaded chunks;
  surface exploring heads for unvisited ground over dry land; `ExploreChunksTask` uses the same map. coal: a surface
  leg or two looking for outcrops before going down
* **exposed ore first**: in the planner's travel estimate and the gather task's choice, ore that touches air beats
  buried ore at a similar distance
* **clusters**: the gather task mines what is in reach and the rest of the vein / tree (up to 7 blocks) and then picks
  up once; nothing dropped means no waiting (5 ticks); always a last sweep before it ends or fails
* **beds**: a bed (3 wool from sheep + planks) when it is cheap (< 3 min), put down before the iron mining, by the
  portal, and before the stronghold trip, to move the spawn there. at night with a bed in the bag and nothing hostile
  near, a chore puts it down, sleeps the night away and picks it back up (not while the end run hunts endermen)
* **chests** (`ai/tasks/chesttasks.cs`): unopened chests / barrels out in the world (not ours, not in spawn
  protection, not by our home or spawn) are a planner source for items chest loot commonly holds (a modest generic
  amount per chest), a detour within 24 blocks while walking, and are remembered as looted. our own **stash**:
  before the portal and before the stronghold, when at the base (a waypoint, the portal or the stash within 50), the
  surplus diamonds / iron / gold / emeralds / obsidian beyond what the rest of the run needs go into a chest there
  (kind "stash" with its contents); the kit takes them back out before mining for them
* **stalls**: food animal sightings are remembered and gone back to before exploring; a failure for a new reason
  counts half a strike, and transient ones (night, mobs, full inventory, timeouts) rest 90 s instead of 3 minutes
* shared radii in `Constants` (tables, furnaces, mining, hunting, fluids, lava) so the plan and the task agree; a mine
  plan the gather task would not go for counts as a failed way and is planned again

## the end run (`!end`, `ai/goals/endrun.cs`)

decided fresh every round from the inventory and the dimension, so it carries on after deaths, disconnects or a !stop:

1. overworld gear (the nether run's kit) plus a bow and 40 arrows (blazes have to be shot; the nether has no spiders
   or chickens), then the nether run builds and enters the portal
2. nether: blaze rods (`BlazeRodTask`): find a fortress (nether bricks appear in the block index as chunks load,
   `ExploreChunksTask` heads for unseen chunks), go to its spawner, build a one block cobblestone bunker beside it open
   toward the spawner, shoot blazes with the bow (aimed above them for the drop), raise the shield whenever a blaze in
   sight is charged (it glows 3 s before its three fireballs), sword when one floats into reach, collect the rods
3. nether: ender pearls in a warped forest (`PearlTask`): stare an enderman down from a safe spot, stand still, swing
   when it comes (they never teleport away from a sword hit; chasing them over cliffs is how bots die)
4. back home through the portal we came out of (waypoint `portal_the_nether`), more pearls at night if still short
5. eyes of ender: `ender_pearl + blaze_powder`; 12 for an empty portal (or exactly what the real portal lacks once
   seen) + 2 spare
6. stronghold (`StrongholdTask`): throw an eye, read its flight (the server flies it 12 blocks straight at the
   stronghold), throw a second 40 blocks to the side and intersect the two lines: exact to a block from 1500 away.
   pick the eyes back up, travel in legs, and the portal room's frames show up in the block index from the surface;
   dig down, fill every empty frame from outside the ring, jump in
7. the dragon (`DragonTask`, below)

## the dragon (`ai/tasks/dragontask.cs`)

from the 26.3 code, the facts the fight is built on:
* a perched dragon (phases 5-7) takes **no damage from arrows** (`AbstractDragonSittingPhase.onHurt`): perched means
  the sword, flying means the bow
* its wings push (and in flight hurt) anything within 6 blocks ahead / behind its body and ~10 to the sides; the head
  is 6.5 blocks in front of the body and hurts what is within 1.5 of it. so the one safe spot is about 2 blocks
  straight in front of the head, and while it looks about it turns to face the nearest player
* a crystal heals it while it is within 32 blocks; caged crystals (iron bars on every side and a roof) stop arrows
* a crystal explodes with power 6 (kills within ~5 blocks, hurts within 12)
* breath clouds grow (a fireball's from 3 to 7 blocks over 30 s): their real radius comes from the entity data

so:
1. onto the island; out of any cloud (also a general survival reflex now, `EscapeCloud`); out of a falling
   fireball's way (no shield for those, the cloud lands all the same)
2. **crystals first**. every shot is an exact arrow arc (`interact/ballistics.cs`: 3 blocks a tick, x0.99 drag,
   -0.05 gravity, the flat and the lob solution) traced tick by tick against the blocks, so it knows before letting go
   whether the pillar's edge is in the way. no clear arc from here: it walks to a spot on the island that has one
   (rings around the pillar, the arc must stay clear with the eye 0.25 off the spot's centre)
3. caged crystals: wait for the dragon to land or perch (the climb has no walls), pillar up beside the cage on the
   island side, wall in the top of the tower (3 sides, 3 high: the wings push 4 blocks a tick through a shield), break
   the two bars level with the crystal, dig back down its own tower, shoot through the window from 13+ blocks
4. perched: the sword on the head from the safe spot, coming round the front if it is beside or behind it
5. flying: led arrows. entities get a measured `Motion` from their position updates (the server sends no velocity
   for the dragon); the aim is solved for where the dragon will be after the arrow's flight time, again every tick
   of the draw
6. falls: the water bucket clutch (below)

## the water bucket clutch (`ai/survival/clutch.cs`)

first of all the reflexes. falling far enough to get hurt (more than ~5 blocks) with a water bucket, not in the
nether: look at the block it will land on (the highest under any corner of the body, followed along a sideways fall),
and put water on it once that block is within the server's reach (4.5 from the eyes, measured from the last position
the server has), land in it, scoop it back up. not onto water, hay, slime, honey or powder snow.

## moving (`pathing/`)

the pathfinder plans over blocks; the navigator turns the plan into keys through the same physics the server runs.

* **moves**: walk, step up / down, fall, diagonal, swim, dig through, bridge (several blocks in one plan), pillar,
  dig down, ladders and vines, doors and gates, and parkour: a running jump over a 1-3 block gap at the same level,
  up one over a 1 block gap, or down across a gap. a jump over lava is never planned, one over a deep drop costs more
* **steering like a player**: it heads for the furthest point of the path a straight line reaches over solid floor
  (corners cut, zig zags straightened) and presses WASD relative to where the head points right now, so the body
  already moves the right way while the head turns (28 degrees a tick). it sprints whenever it goes forward,
  sprint jumps down long clear straights (~30% faster), sprints down straight stairs, and never sprints into a step
  down that turns or ends at a cliff (a sprint carries ~1.7 blocks past a drop)
* **local steering** (`pathing/steering/`, the mineflayer-movement idea): each tick it fans 25 headings out around
  the point it is heading for and scores each one: heads for the target (proximity), turns little from last tick
  (conformity), room to walk that way with drops, lava and fire counted as walls (clearance), stays on the next 8
  path cells (corridor), misses other players and mobs (crowd). weights are in `Constants.Steer*`. the pathfinder
  still picks the route; steering only bends the heading on flat traverse / diagonal steps (bots walk round each
  other instead of into each other). jumps, bridges, pillars, ladders, stairs and parkour stay scripted. the same
  steerer (`bot.Nav.Steer`) drives the close-in melee chase (head on the target, feet strafing round teammates
  and edges, the way a player strafes in) and the no-path straight run in `huntplayertask.search`
* **no turning round**: once a block it was heading for is behind it (momentum, a hop) it carries on to the next step
  instead of turning back to it, and right next to a block's centre it keeps its heading. this was the 360 it did
  after stepping down
* **jumps** are timed by running the physics forward on a copy of the body each tick: "jump now and hold forward:
  where does it land?" it jumps at the edge once that lands on the path; when even the best jump from here (sprint to
  the edge, jump there) would fall short it brakes, backs up as far as the runway allows and runs at it again, and
  after two short runs plans around the gap
* **doors and gates**: a closed wooden door or gate is right clicked and walked through, never broken; doors only
  along their way through (the open panel leaves 13/16 of a block), so it strafes onto the doorway's centre line.
  iron doors are walls. block state properties (open, facing, half...) come from `data/blockprops.json`
* **ladders**: walked into, then it faces the wall the ladder hangs on, pushes into it and holds jump; near the top
  it turns toward where the path leaves the ladder. going down it just lets go (sneaking would hold it still)

tested on a course in the air (2026-11-08, `!goto`): a 31 block straight at sprint speed with sprint jumps, gaps of
1, 2 and 3 blocks and a jump up one, a closed oak door, a closed fence gate, a 6 rung ladder: all of it in 14-16 s
with no replans. also down the ladder (4 s), 20 stairs down with a turn (5 s, was 10 s), a 28 block tunnel through
stone with an iron pickaxe (13 s), a 6 block gap bridged in one plan (11 s).

* **teammates are terrain**: a path never digs out the column a teammate stands on, and a teammate's cell (and a
  high, exposed cell right beside one: a pillar top, a narrow bridge) costs extra (`Constants.NavMate*`), so bots
  going up to a sky base build their own pillars a block or two apart instead of shoving each other off one
* **predicted blocks**: a block we place or break is changed in our copy of the world at once and settled at the
  server's ack to whatever the server last said (`Placer.ServerSays` / `OnAck`), the way the game's client does.
  without it a placement the server turned down stayed as a ghost block, and bots walked out onto them in the air
* `TOBENATE_NAVDBG=1` logs every step of every path (move, cells, what is under it)

## fighting

* **getting to them**: the melee goal is a spot level with the target (a block up or down) within two blocks across
  (`GoalMelee`): up on their platform, down in their hole, inside their walls; not underneath them. a block between
  us and them once close (their wall) is dug through, never one a teammate stands on (`Combat.HoldsUpMate`)
* **out of reach**: a failed path search waits longer each time; three in a row, or half a minute of trying
  without getting any closer while they stay put (`PlayerFight.NoWay`), and the player is out of reach: the bow
  is used from closer in, the hunt or brawl ends, and the war leaves them be for `Constants.UnreachableMs` unless
  they move (`Coordinator.Unreachable`): no strike, no defend, no brawl on them
* **footwork** (strafing, stepping back after a hit, lunging) only on firm ground: not while a path is still
  climbing or crossing, and never toward a drop of more than a block
* **friendly fire**: a sword's sweep hits everyone beside the target, so with a teammate there the axe is used (no
  sweep), or only crits and sprint hits; a hit from a teammate is never answered (`PlayerDefense`)
* the shield: see below. ghasts are never chased
* hovering mobs are fought from the ground under them; the bot does not chase blazes or endermen over bridges
* it crouches when guarding or trading hits next to a drop, and never backs off an edge (fortress bridges have no rails)
* endermen are fought, never fled from (they teleport after you)
* skeletons and other ground archers are charged and killed when it is armed, not badly hurt and not surrounded: the
  shield does not stand there blocking every draw (8 of 18 deaths in one log were slow arrow attrition that way)
* a task can take over a mob type from the reflexes (`brain.TaskFights`) and interrupt its own children when a fight
  starts (`BotTask.Interrupts`)
* hunting one player (`!hunt name`): an unknown or badly geared target gets a quick stone sword + axe + food; once it
  sees real gear on them from a distance it prepares more. on the war the war sees to the kit (see "the war")

## the fleet (`manage/coordinator/`)

the bots of one process share what they see and split work:

* sightings: where every player was last seen, which way they were going, what they wear and their health, by any bot
* claims: the tree / vein / mob / container a bot is working on, so the others pick another
* squads: the bots on one target gather out of its reach (`Coordinator.Muster`) and go in together
* gear: each bot's best per role (armor slot, sword, axe, shield) and the iron its kit still lacks: spare pieces and
  spare iron are walked over and thrown to whoever gains most (`GearShare`, `GiveGearTask`)
* the war, the home and the intel, below

## the war (`!hunt all`, `!war`; `ai/war/`, `manage/coordinator/coordinator.war.cs`)

one plan for the whole fleet, worked out once a second from both sides' strength (`FightModel.Odds`), instead of each
bot running at the next player it sees. (the war replaced "hunting everyone" after 2026-11-11: bots fought at gear 0
against players at gear 20 and were only ever free food and tools for them.)

| mode | when | what the bots do |
| --- | --- | --- |
| build | not strong enough | everyone gets the war kit (`WarKit`: full iron, iron sword, an axe, a shield, food; each armor piece is made as soon as a mining run brings its iron); fights only ones clearly won alone (`PlanMargin`), a fair fight (1.56) with two or more of us there; falls back from an enemy it would lose to (`FallBackTask`, toward the others / home) and calls the others while it does |
| assault | armed bots (kitted, or armed with 12+ hp) >= max(3, 2 per enemy) and odds >= `AssaultMargin` (3.0; 2.2 against people seen in next to nothing, `WeakGear`) | they gather and go in together on one target at a time (focus fire: the most hurt, then the least geared); called off when half of them are down. this is also the early-game pressure: three stone swords on a player in nothing |
| raid | a known enemy base whose owners are offline, dead or >120 blocks away | up to 4 armed bots empty its chests, barrels, furnaces, smokers and shulker boxes (most valuable first) and break its beds; they turn back when an owner shows up |
| defend | enemies within 40 blocks of our home and the odds with everyone near are ours | everyone armed within 160 blocks fights them at home |

helping: a bot hit by a player, or falling back from one, calls for help (`Coordinator.CallForHelp`, 3 s, renewed
while it runs). any of us within 32 blocks comes when the odds with everyone around the caller are ours (bare hands
count with three of us). a plan change only drops a bot's job when the bot can start its new role now.

each bot (`WarTask`) picks its job from one list in priority order: a fight it should not walk away from, food when
starving, its things where it died, loot (a dead player's pile, a piece thrown to it), its role (strike / raid /
scout), handing spares to teammates, home chores, the war kit, then (kitted) iron for teammates, food, a bow and
arrows, and waiting at home. while the fleet builds, one armed bot scouts: it shadows the enemy from 26-44 blocks
(their position, their kit, where they live) and never starts a fight. armed bots with a pickaxe that still need iron
work the night underground instead of hiding in a hole (`Brain.NightWork`).

## the home (`coordinator.home.cs`, `ai/war/wartask.home.cs`, `ai/war/fleetstash.cs`)

founded once per server where the fleet is (the bot on the surface nearest its middle, 100+ blocks from world spawn
where everyone without a bed respawns, 150+ blocks from any known enemy base), kept in `home.json` next to
`fleet.json` (moved to `memory.last` / `memory_old_*` by `--fresh` and the new world button). it is given up and
founded again when the world border shrinks over it, or when an enemy base turns up within 100 blocks (50 once the
hideout is dug), at most every 10 minutes.

* the hideout (`ai/war/hideouttask.cs`): one armed bot with a pickaxe (the "hideout" role) digs a 7x7x3 room 10 blocks
  under the home in solid ground (no fluid, no cave under the floor; deeper or a little to the side if not), lights the
  corners with torches, and the home moves into it. beds and the stash wait for it (10 minutes at most, two tries)

* a bed for every bot (once it has its stone tools): deaths respawn at home, with the others. a bot never sets its
  spawn at a bed that is not ours (on the war only our own beds count), and never cooks or crafts at an enemy's
  furnace or table
* the stash: chests by the home. a bot near home puts in what it does not need (iron past its kit, diamonds, gold,
  food past 40 points, gear nobody near is short of) and takes out what its kit lacks; what each chest holds is known
  to the whole fleet
* the leash: exploring stays within 220 blocks of home (330 looking for animals), so the fleet stays one fleet
* kitted bots work for the fleet: iron for teammates still short (walked over and thrown to them, up to ~200 blocks;
  the one receiving stops and meets the giver), a spare kit's worth (32 ingots) in the stash for the next death, food
  for the stash from animals close by, then a bucket (falls, the farm), a bow and arrows if cheap here; and food
  for a starving teammate, walked over and thrown to them
* the farm (`ai/war/farmtask.cs`): one kitted bot at a time (the "farmer" role) visits every 4 minutes: a hoe and
  seeds if it has none, tills up to 12 cells by water near home (a water bucket poured into a hole when there is
  none), plants, harvests ripe wheat (age 7) and replants, bakes bread; the bread goes in the stash. (26.3: a hoe does
  nothing with a shield in the offhand unless sneaking, so it crouches to till)
* idle bots wait at home, which is where raiders are met

## intel (`coordinator.intel.cs`, `ai/war/intelwatch.cs`)

enemy bases are found by watching, not told: every second an enemy is in sight warms the spot they stand on, and the
chests, furnaces, beds and crafting tables around them are noted (only ones none of us placed: `Placer` reports ours).
the locator bar adds what is out of sight: a block fix (inside view distance) or a chunk fix (to 332 blocks) warms
the spot too, is a sighting for the hunts and raids, and a block fix gets its surroundings looked over. the time
counts where they stay (in full standing about, 0.4 walking, almost nothing running) and not while they fight one
of us, so trails and fights warm nothing. base blocks in a spot an enemy spent 45+ seconds in are their base; never
within 40 blocks of our own home; both halves of our beds are ours. a chest or bed that appears (a block update)
with one of them right there and none of us is one they placed (`NoteBlockAppeared`): the surest sign. blocks near a
bell (48) or a spawner (10) are the world's (a village house, a dungeon) and only count once someone is seen building
there, and a lone chest is not a base. kept in `intel.json` (archived like `home.json`), so restarts remember. a strike only starts once the enemy's kit has been seen
(the scout goes to look when it has not) and the war has run a few seconds.

## the shield (`ai/survival/shield.cs`)

from the 26.3 code: a raised shield blocks 100% of a hit whose source is within 90 degrees of where the head faces,
horizontally only; it works 5 ticks after it goes up; it cannot be held while swinging and slows walking to a fifth; an
axe hit disables it for a few seconds (cooldown packet); piercing arrows go through. so:

* reflex, every tick before anything else: raise it toward an arrow / fireball / trident flying at us (projectile
  velocity vs our position), a skeleton, pillager or player drawing a bow (living entity "using item" flag), a charged
  blaze or charging ghast, or a creeper about to go off within 3 blocks (too close to outrun). yaw toward the threat,
  crouched (no knockback off edges), held 8 ticks past the threat
* melee: shield up while the sword recharges; it comes down for our hit when every attacker in reach has just swung
  (a mob that swung needs ~20 ticks before the next) or has not swung for a while, then goes straight back up
* never while eating or drawing our bow, never while it is disabled

tested in a sealed arena: two skeletons, 7 shots blocked / 1 through; three zombies, 3 hits taken with the shield vs 5
without, all three killed in ~11 s either way.

## spawn protection

the server never says its `spawn-protection` radius. the bot knows the world spawn (set default spawn position packet)
and its op level (entity event 24-28; ops are not protected), assumes `spawnProtection` from config (16, vanilla default)
and widens it whenever the server refuses something with "build.spawn_protection". inside the square it never breaks,
places, or right clicks blocks (tables, furnaces, buckets are refused there too): the pathfinder will not dig or build
there, gathering skips those blocks, and it walks out before placing a table or furnace.

## commands (chat or console)

```
!end                    the full run into the end
!nether                 the full run to the nether
!stronghold | !blaze n | !pearls n | !portal-home   single stages of the end run
!get <item> [n]         obtain anything the planner can work out ("!get 3 iron_ingot", "!get oak log 64")
!plan <item> [n]        explain how it would do it and how long it would take
!mine <block> [n]       mine blocks of a type
!hunt <mob> [n]         hunt a mob type
!hunt <player> [x y z]  track a player down (coordinates are a hint); several bots on one player act as a squad
!hunt <p1> <p2> ...     a fleet war on those players (see "the war")
!hunt all  /  !war      the fleet's war on every player who is not one of us: gear up, raid, strike, defend
!hunt all               a fleet hunt of everyone on the server, until !stop
!attack <player> [fist]  fight a player until they die: best weapon (or bare hands), chases, crits
!food                   stock up on food
!craft <item> [n]       same as !get
!come / !follow [name]  come to / follow a player
!goto x y z | x z       walk somewhere
!sethome / !home        remember / return to a place
!where <thing>          where it last saw / placed something (furnace, crafting_table, iron_ore, home, death...)
!status / !inv          what it is doing, vitals, inventory
!timeline               where this session's time went (stages, task kinds, obtain steps vs estimates, failures)
!drop <item>            throw an item to you
!stop                   cancel everything
```

config (`config.json` -> `ai`): `enabled`, `autoGoal` (e.g. `"nether"` to start on join), `owners` (who may command
it; empty = anyone), `announce` (talk about decisions), `chatty` (talk about every sub step), `debug` (log plans), `gearProfile` (`"safe"` full iron armor, default; `"fast"` chestplate and leggings only).

## knowledge of the world

the bot sees what a client receives: every chunk in view distance, including underground blocks. the block index
(`world/blockindex.cs`) scans each chunk once and keeps positions of interesting blocks (ores, logs, crafting tables,
furnaces, lava, water, ...), per dimension, also after the chunk unloads, so it remembers what it saw. that is how it
knows there is iron 6 blocks under its feet without caving around first.

## regenerating the data

```
bash tools/gamedump/run.sh       # needs the 26.3 server jar + libraries (work/testserver)
```

writes `data/game.json` (items, blocks, entities, registries from the real registries), `data/recipes.json`,
`data/tags.json` and `data/loot.json` (from the jar's data pack).

block state properties (`data/blockprops.json`) come from the server's own block report:

```
java -DbundlerMainClass=net.minecraft.data.Main -jar server.jar --reports --output gen
python tools/blockprops/blockprops.py gen/reports/blocks.json data/blockprops.json
```

the script checks that every state decodes back to the report (properties in name order, the last one varying
fastest) before it writes.

## safety rules it follows

* never digs a block that touches water (floods the tunnel) or lava (lets it out); never digs the block it stands on
  when lava or a drop is under it; keeps away from lava edges when pathing
* only mines obsidian that no longer touches lava; pours more water first where it does
* comes up for air, escapes lava towards the nearest dry block, flees when low on health / outnumbered / a creeper fuses
* replaces a pickaxe before it breaks, picks its crafting table back up, drops junk when the inventory fills up
* never mines its own portal frame (remembered in memory), counts frame obsidian towards the 10 needed
* after a death it goes back for its items if the spot is close (< 300 blocks) and was not lava

## what has been tested

peaceful test server:
* `!get 16 spruce_log` from nothing (75 s, estimate 71 s), `!get iron_pickaxe` from logs (~1 min 40 s)
* the whole nether run in stages; swimming, surfacing, water buckets (also from under ice), dig / bridge / pillar paths

normal difficulty test server (2026-11-08), each end run stage on its own:
* stronghold: two throws located it within a block of `/locate` from 1,567 blocks away; walked there, found the frames
  from the surface, dug down 75 blocks, filled 11 frames, entered the end
* blaze rods: with a bow, 4 blazes / 3 rods in 3 minutes from a nether fortress spawner. melee only did not work
  (about ten deaths: fire, knockback off bridges, fireballs from out of reach), hence the bow in the kit
* ender pearls: endermen in a warped forest, stare + stand still + swing: ~20 s a kill
* full fresh world `!end` run: stone -> iron -> diamonds -> obsidian in under 30 minutes when nothing goes wrong;
  early deaths to creepers / zombies at night without armor led to the night shelter reflex and the creeper escape

the dragon (2026-11-08, test bot put on the island with iron armor, diamond sword, bow, 128 arrows, shield,
cobblestone and a water bucket):
* 5 open crystals in 30 s (flat shots and lobs over the pillar edges, 1-8 arrows each), both caged ones by opening a
  window from a tower and shooting through it from the ground (2 and 5 arrows)
* a 21 block fall off the cage tower saved by the water bucket clutch; the clutch also 3 of 3 from 62-65 blocks
* the dragon from 200 to 0 in about 4 minutes: head hits during perches (7 a hit) and led arrows in flight; killed it
  ("free the end")

## limits / not tested yet

* the dragon fight works when started with a full kit (see tested); deaths before that were to breath, endermen that
  were already angry and falls. caged crystal towers are still the riskiest part
* a full uninterrupted `!end` run has not finished yet
* collecting obsidian is slow: natural obsidian next to lava is skipped, pools need a shore at lava level
* water flowing into a tunnel is not simulated (the physics has no fluid push); the pathfinder digs around water instead
* it does not trade, barter with piglins or brew. chest loot uses a generic per-chest expectation (the world does not say which structure a chest belongs to)
