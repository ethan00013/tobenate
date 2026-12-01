namespace Tobenate;

/// <summary>
/// the few things the game's data does not say and that have to be written down by hand: judgement calls
/// (what is worth running from), mob behavior the game only has in AI code (which mobs hover), and tuning numbers.
/// everything else (who is hostile, health, damage, spawn light, bed rules...) comes from data/*.json, dumped from the
/// real game by tools/gamedump.
/// </summary>
public static class Constants
{
    // ------------------------------------------------------------------ mobs

    /// <summary>
    /// mobs that hover or fly without a flying_speed attribute (their flight is in their AI code): walk below them
    /// instead of pathing into the air. (mobs with a flying_speed attribute count as flying already.)
    /// </summary>
    public static readonly HashSet<string> Hovering = new() { "blaze", "phantom", "vex", "breeze", "ender_dragon", "bat" };

    /// <summary>mobs that shoot without being a RangedAttackMob in the game's code (fireballs, lasers, bullets, spells).</summary>
    public static readonly HashSet<string> Shooters = new() { "blaze", "ghast", "guardian", "elder_guardian", "shulker", "breeze", "evoker" };

    /// <summary>mobs that cannot be killed the normal way: never fought, always walked away from.</summary>
    public static readonly HashSet<string> Unkillable = new() { "creaking" };

    /// <summary>
    /// mobs never hunted for their drops although the game spawns them naturally: cave spiders live by mineshaft
    /// spawners and poison you, phantoms come only to the sleepless, silverfish and endermites only out of blocks and
    /// pearls, piglins are traded with rather than killed, dolphins and nautiluses are friendly sea life.
    /// </summary>
    public static readonly HashSet<string> NotHunted = new() { "cave_spider", "phantom", "silverfish", "endermite", "piglin", "dolphin", "nautilus" };

    /// <summary>projectile entities that do not hurt (never shielded or dodged).</summary>
    public static readonly HashSet<string> HarmlessProjectiles = new()
        { "ender_pearl", "experience_bottle", "fishing_bobber", "eye_of_ender", "firework_rocket", "egg", "snowball" };

    /// <summary>a mob this tough (max health) or this hard-hitting (attack damage) is not a fight we pick: run.</summary>
    public const double FormidableHealth = 80, FormidableDamage = 12;

    /// <summary>fight priority: a lower factor makes a mob the target sooner at the same distance.</summary>
    public const double ExploderPriority = 0.6, ShooterPriority = 0.8;

    /// <summary>
    /// sky light is dimmed by this much at night (the sky darkening is 11 at midnight, Level.updateSkyBrightness),
    /// what decides whether a sky-lit block is dark enough for monsters.
    /// </summary>
    public const int NightSkyDarken = 11;

    // ------------------------------------------------------------------ falling

    /// <summary>
    /// the player's safe_fall_distance attribute (3 by default, Attributes.SAFE_FALL_DISTANCE): fall damage is
    /// ceil(fall distance - this). no path may drop the bot further than this onto anything but water.
    /// </summary>
    public const int SafeFallDistance = 3;

    /// <summary>how high a jump rises above the take-off block (LivingEntity jump power 0.42 with gravity: ~1.25),
    /// added to the drop of a jump down.</summary>
    public const double JumpApex = 1.25;

    // ------------------------------------------------------------------ fighting

    /// <summary>
    /// with a blaze this close the bow stays away and the sword comes out (a bow drawn point blank is a sword not
    /// swung, and a draw holds us still while it burns us).
    /// </summary>
    public const double BowMinRange = 6;

    /// <summary>fire this many blocks to the side of us (on the floor around) is punched out.</summary>
    public const int FireReach = 2;

    // ------------------------------------------------------------------ the end

    /// <summary>
    /// the main island, for the dragon fight: further from 0 0 than this is "off the island, go back". the crystal
    /// pillars stand ~43 out (EndSpikeFeature: radius 42), so the spots to shoot them from must fit inside too.
    /// </summary>
    public const double EndIslandRadius = 64;

    // ------------------------------------------------------------------ the stronghold

    /// <summary>blocks walked along an eye's bearing before another eye is thrown to check it.</summary>
    public const double EyeThrowSpacing = 400;

    /// <summary>eyes thrown at most looking for the stronghold (each breaks 1 time in 5).</summary>
    public const int MaxEyeThrows = 10;

    /// <summary>ticks before a bow is drawn again after a draw was let go without shooting.</summary>
    public const int BowRedrawTicks = 10;

    // ------------------------------------------------------------------ items

    /// <summary>
    /// tool and armor materials, worst first. the game keeps these as separate ToolMaterial / ArmorMaterial constants
    /// with no order of their own, so the order a player upgrades in is written down here.
    /// </summary>
    /// <summary>
    /// thrown items that do no damage to a player but knock them back (Snowball/ThrownEgg onHitEntity): good for
    /// knocking someone off a pillar or a ledge. speed and gravity from ThrowableItemProjectile / Snowball.
    /// </summary>
    public static readonly string[] KnockbackThrowables = { "snowball", "egg", "blue_egg", "brown_egg" };
    public const double ThrowSpeed = 1.5, ThrowGravity = 0.03;

    public static readonly string[] MaterialTiers = { "wooden", "stone", "copper", "iron", "diamond", "netherite" };

    // ------------------------------------------------------------------ the bag: what is worth carrying (judgement calls)

    /// <summary>never picked up, first thrown out: things the bot has no use for at all.</summary>
    public static readonly HashSet<string> Junk = new()
    {
        "moss_carpet", "glow_lichen", "pointed_dripstone", "poisonous_potato", "pufferfish", "dead_bush", "short_grass", "fern",
        "tall_grass", "large_fern", "vine", "hanging_roots", "small_dripleaf", "big_dripleaf", "spore_blossom", "azalea",
        "flowering_azalea", "moss_block", "sculk_vein", "seagrass", "leaf_litter",
        // stone variants: cobblestone does everything they do (bridges, pillars, furnaces), and carrying them filled the bag
        // until tools were thrown out for room (run 5 dropped its pickaxes and 64 granite a dozen times)
        "granite", "diorite", "andesite", "tuff", "calcite", "dripstone_block",
    };

    /// <summary>
    /// never thrown out to make room: what the long runs are made of (bow and arrow materials, nether and end loot,
    /// ores and ingots, the buckets and the shield).
    /// </summary>
    public static readonly HashSet<string> NeverDrop = new()
    {
        "arrow", "feather", "string", "flint", "bow", "blaze_rod", "blaze_powder", "ender_pearl", "ender_eye", "obsidian",
        "diamond", "iron_ingot", "raw_iron", "gold_ingot", "raw_gold", "coal", "flint_and_steel", "water_bucket", "bucket",
        "shield", "golden_apple", "enchanted_golden_apple",
    };

    /// <summary>
    /// how many of these are worth carrying; past it the rest is clutter. cobblestone and netherrack build bridges,
    /// pillars and bunkers; a little dirt and stone does too.
    /// </summary>
    public static readonly Dictionary<string, int> KeepLimits = new()
    {
        // (a stack of cobblestone is what the runs use; more, and a full bag at the portal site dropped and picked up the
        // same dirt and cobblestone for five minutes, run 2)
        ["cobblestone"] = 64, ["netherrack"] = 64,
        ["dirt"] = 16, ["cobbled_deepslate"] = 32, ["granite"] = 0, ["diorite"] = 0, ["andesite"] = 0, ["deepslate"] = 16, ["stone"] = 16,
        ["wheat_seeds"] = 32, ["gravel"] = 8, ["sand"] = 8, ["red_sand"] = 8, ["rotten_flesh"] = 8,
        ["dripstone_block"] = 0, ["tuff"] = 0, ["calcite"] = 0, ["mud"] = 0, ["clay_ball"] = 0,
    };

    /// <summary>saplings, seeds and flowers: a few are fine, more is clutter.</summary>
    public const int KeepSmallStuff = 8;

    /// <summary>
    /// carried while there is room, first to go when there is not (higher goes first). the run never needs them.
    /// saplings count like seeds.
    /// </summary>
    public static readonly Dictionary<string, int> Clutter = new()
    {
        ["wheat_seeds"] = 60, ["beetroot_seeds"] = 60, ["pumpkin_seeds"] = 60, ["melon_seeds"] = 60, ["feather"] = 60, ["egg"] = 60,
        ["arrow"] = 60, ["bone"] = 60, ["string"] = 60, ["spider_eye"] = 60, ["rotten_flesh"] = 60,
        ["granite"] = 50, ["diorite"] = 50, ["andesite"] = 50, ["tuff"] = 50, ["calcite"] = 50, ["deepslate"] = 50,
        ["gravel"] = 40, ["sand"] = 40, ["red_sand"] = 40,
        ["leather"] = 20,
    };

    // ------------------------------------------------------------------ food (judgement calls)

    /// <summary>never eaten: poison, nausea, random teleports.</summary>
    public static readonly HashSet<string> NeverEat = new() { "pufferfish", "poisonous_potato", "spider_eye", "suspicious_stew", "chorus_fruit" };

    /// <summary>kept for when it matters (eaten only when starving).</summary>
    public static readonly HashSet<string> SaveFood = new() { "golden_apple", "enchanted_golden_apple", "golden_carrot" };

    /// <summary>eaten only when starving: rotten flesh (hunger), raw chicken (food poisoning).</summary>
    public static readonly HashSet<string> EmergencyFood = new() { "rotten_flesh", "chicken" };

    // ------------------------------------------------------------------ the world

    /// <summary>
    /// the y level to dig to for an ore when none is known. the game's ore features spread most ores over wide
    /// ranges (iron peaks at 232 in mountains that may not exist here): these are where a player goes looking.
    /// keys without "deepslate_".
    /// </summary>
    public static readonly Dictionary<string, int> OreLevels = new()
    {
        ["coal_ore"] = 45, ["copper_ore"] = 48, ["iron_ore"] = 16, ["gold_ore"] = -16, ["redstone_ore"] = -56,
        ["lapis_ore"] = -2, ["diamond_ore"] = -54, ["emerald_ore"] = 100,
        // lava pools, above most of the deep dark (wardens)
        ["obsidian"] = -20, ["lava"] = -20, ["crying_obsidian"] = -20,
    };

    /// <summary>the level to look at for anything else underground.</summary>
    public const int DefaultOreLevel = 12;

    /// <summary>
    /// blocks that generate in the world (worth searching and exploring for) beyond what the tags say (#ores, #logs,
    /// #leaves, #base_stone_overworld / nether, #dirt, #sand, #crops, #ice).
    /// </summary>
    public static readonly HashSet<string> NaturalBlocks = new()
    {
        "gravel", "clay", "cobblestone", "obsidian", "short_grass", "tall_grass", "sugar_cane", "pumpkin", "melon", "glowstone",
        "magma_block", "snow_block", "sandstone", "calcite", "soul_sand", "sweet_berry_bush", "bamboo", "cactus", "kelp",
        "hay_block", "bell", "nether_quartz_ore", "grass_block",
    };

    // ------------------------------------------------------------------ blocks (what the game does in code, not data)
    // (fire and campfires come from the #fire / #campfires tags, falling sand and anvils from #sand / #anvil)

    /// <summary>blocks that hurt or trap a player who walks into them.</summary>
    public static readonly HashSet<string> HurtfulBlocks = new()
        { "lava", "cactus", "sweet_berry_bush", "powder_snow", "wither_rose", "magma_block", "pointed_dripstone", "nether_portal", "end_portal", "cobweb", "end_gateway" };

    /// <summary>blocks that set a player alight when stepped or fallen onto.</summary>
    public static readonly HashSet<string> BurningBlocks = new() { "lava", "magma_block" };

    /// <summary>gravity blocks the tags do not cover (FallingBlock subclasses).</summary>
    public static readonly HashSet<string> FallingBlocks = new() { "gravel", "suspicious_gravel", "pointed_dripstone" };

    // ---- building (pillaring, bridging): see Interact.BuildBlocks and the navigator

    /// <summary>block tags whose blocks, and what breaking them drops, the bot builds with. everything else about a block comes from the game data.</summary>
    public static readonly string[] BuildBlockTags = { "base_stone_overworld", "base_stone_nether", "dirt" };
    /// <summary>how many blocks the planner is asked about when it prices one kind of block (the price is seconds per block).</summary>
    public const int BuildProbeCount = 16;
    /// <summary>ticks a block's price (and the cheapest block to get) is remembered.</summary>
    public const long BuildCostTtlTicks = 20 * 120;
    /// <summary>extra blocks fetched beyond what a route needs (a placement that misses, a block lost to a mob).</summary>
    public const int BuildBlockMargin = 4;
    /// <summary>path cost (ticks) added to every placement while the bag holds no blocks: walking round is preferred over going to get blocks.</summary>
    public const double NavMissingBlockPenalty = 160;
    /// <summary>ticks before a route that needs blocks is planned that way again after fetching them failed.</summary>
    public const long SupplyRetryTicks = 20 * 90;
    /// <summary>ticks a bot steps away from someone standing where its next block goes before it plans again.</summary>
    public const int CrowdYieldTicks = 12;
    /// <summary>nodes a path search may expand when closing in on a fighter: enough to plan a tower up to someone on a sky platform.</summary>
    public const int NavNodesFight = 16000;
    /// <summary>ms of path search per tick (the tick is 50), and for the next leg planned while walking the last one.</summary>
    public const double NavSearchBudgetMs = 18, NavAheadBudgetMs = 4;
    /// <summary>a partial path is this far walked (fraction of its steps, or steps left) when the next leg starts being planned.</summary>
    public const double NavAheadAt = 0.7;
    public const int NavAheadSteps = 15;
    /// <summary>ticks standing on the same block (not digging) before the path is given up on and searched again.</summary>
    public const int NavStuckTicks = 160;
    /// <summary>ticks one step may take without digging before it is given up on (25 s).</summary>
    public const int NavStepTimeoutTicks = 500;
    /// <summary>replans (and next legs) one trip may take before it fails.</summary>
    public const int NavMaxReplans = 60;
    /// <summary>ticks to wait for a clicked door to swing open, and after which two clicks that did not open it give up.</summary>
    public const int NavDoorWaitTicks = 20, NavDoorGiveUpTicks = 60;
    /// <summary>ticks a goal that just failed stays failed when asked for again the same way (nothing in the bag changed).</summary>
    public const int NavFailBackoffTicks = 20;

    /// <summary>blocks not to stand on: they hurt (magma, cactus), sink (powder snow). beds (bounce) come from #beds.</summary>
    public static readonly HashSet<string> BadFloorBlocks = new() { "magma_block", "cactus", "powder_snow" };

    /// <summary>never broken on the way somewhere: unbreakable in practice, or ours and useful (stations, chests).</summary>
    public static readonly HashSet<string> NeverBreak = new()
        { "bedrock", "barrier", "end_portal_frame", "reinforced_deepslate", "spawner", "chest", "furnace", "crafting_table", "barrel" };

    // ------------------------------------------------------------------ dashboard

    /// <summary>the web dashboard (http://localhost:8000).</summary>
    public const int WebPort = 8000;

    /// <summary>ticks between dashboard snapshots (5 = four a second).</summary>
    public const int WebSnapshotInterval = 5;
    /// <summary>ticks between rebuilds of the one-line summary the fleet page shows for each bot.</summary>
    public const int FleetSummaryInterval = 10;

    /// <summary>the 3D view's box around the bot: blocks to each side, below and above the feet, rebuilt every so many ticks.</summary>
    public const int WebBlocksRadius = 32, WebBlocksBelow = 20, WebBlocksAbove = 24, WebBlocksInterval = 20;

    /// <summary>the map tab: chunks per side of one map region (one PNG, 16 px a chunk); drawn regions kept ready.</summary>
    public const int AtlasRegionChunks = 32, AtlasDrawnCache = 96;
    /// <summary>how often changed map regions are written to disk, and how soon a chunk another bot just mapped is mapped again.</summary>
    public const int AtlasSaveMs = 30_000, AtlasRescanMs = 10_000;
    /// <summary>the most markers the map keeps, and the longest label and note.</summary>
    public const int MapMarkersMax = 2000, MapMarkerLabel = 60, MapMarkerNote = 500;
    /// <summary>ms a page counts as watching after it last asked: the full state, the block box, the live feed.</summary>
    public const int WebStateWatchMs = 4000, WebBlocksWatchMs = 5000, WebLiveListenMs = 3000;
    /// <summary>the live feed: how often it looks for a new line (ms), and the most it stays silent before a keep-alive comment.</summary>
    public const int WebLivePollMs = 25, WebLivePingMs = 3000;

    // ------------------------------------------------------------------ connection and hands

    /// <summary>ms without a packet (or with a send stuck) before the connection counts as dead (the game's read timeout is 30 s).</summary>
    public const int NetTimeoutMs = 30_000;
    /// <summary>ms a connection attempt may take.</summary>
    public const int NetConnectTimeoutMs = 10_000;
    /// <summary>the chunks per tick we tell the server we can take (ChunkBatchReceived; what an idle client reports).</summary>
    public const float ChunkBatchRate = 25f;
    /// <summary>ticks on the death screen before asking to respawn.</summary>
    public const int RespawnDelayTicks = 30;
    /// <summary>ms the shutdown waits for the bots to end their runs (and save their memory).</summary>
    public const int ShutdownWaitMs = 5000;
    /// <summary>a block being dug must stay this close to the eyes (the server allows 4.5 + 1); ticks between breaks (destroyDelay).</summary>
    public const double DigReach = 5.2;
    public const int DestroyDelayTicks = 5;
    /// <summary>ticks between right clicks (Minecraft.rightClickDelay).</summary>
    public const int RightClickDelayTicks = 4;

    // ------------------------------------------------------------------ opportunities

    /// <summary>pick up worthwhile items lying within this many blocks while doing something else.</summary>
    public const double PickupRadius = 10;

    /// <summary>kill a food animal on the way when it is this close and food is below the goal.</summary>
    public const double OpportunisticHuntRadius = 12;

    /// <summary>food points (hunger) carried before opportunistic hunting stops.</summary>
    public const int FoodGoal = 40;

    /// <summary>how far to go to a known bed to sleep / set the spawn point.</summary>
    public const double BedSearchRadius = 48;

    /// <summary>
    /// a bed is only slept in (made the spawn) with this much sky light (some open sky) or block light (a lit room) at it:
    /// a spawn in a dark cave is a respawn into the mobs that killed us.
    /// </summary>
    public const int BedMinSkyLight = 4, BedMinBlockLight = 8;

    /// <summary>ticks between looks for something worth doing on the way.</summary>
    public const int OpportunityInterval = 20;

    /// <summary>detour to a known, unlooted chest this close while walking (when the bag has room).</summary>
    public const double ChestDetourRadius = 24;

    // ------------------------------------------------------------------ planner and tasks: the same radii
    // (a plan that counts a block the task then refuses to go for is a plan that fails)

    /// <summary>how far known blocks count for mining (planner) and are gone for (gather task).</summary>
    public const double MineSearchRadius = 160;

    /// <summary>a crafting table this close is used instead of making / placing one.</summary>
    public const double TableRadius = 32;

    /// <summary>a free furnace this close is used instead of making / placing one.</summary>
    public const double FurnaceRadius = 40;

    /// <summary>mobs this close count as "around" for hunting (planner) and are chased (hunt task).</summary>
    public const double HuntSearchRadius = 72;

    /// <summary>water / lava sources this far are filled from (planner and bucket task).</summary>
    public const double FluidSearchRadius = 128;

    /// <summary>lava this far is cast into obsidian (planner and obsidian task).</summary>
    public const double LavaPoolRadius = 96;

    /// <summary>an item counts as chest loot for the planner when the average chest holds at least this many.</summary>
    public const double MinChestLoot = 0.1;

    /// <summary>known unlooted chests this far count as a source of loot for the planner.</summary>
    public const double LootChestRadius = 96;

    /// <summary>"at the base": a stored waypoint, our portal or the stash this close (stash deposits only happen there).</summary>
    public const double StashBaseRadius = 50;

    /// <summary>how long (game ticks) a food animal sighting is worth heading back to.</summary>
    public const long AnimalSightingAge = 24000;

    // ------------------------------------------------------------------ failures and getting stuck

    /// <summary>the first ban of something that failed (bot ticks); each further failure doubles it, up to the max.</summary>
    public const long FailureBanTicks = 20 * 60, FailureMaxBanTicks = 20 * 60 * 30;

    /// <summary>a block given up on (unreachable, dangerous) is left alone this long at first.</summary>
    public const long BlockBanTicks = 20 * 60 * 10;

    /// <summary>a failure this old is forgotten (the next one starts from the short ban again).</summary>
    public const long FailureMemoryTicks = 20 * 60 * 20;

    /// <summary>
    /// no progress for this long (not moved <see cref="StuckMoveDistance"/> blocks, nothing useful gained) while a task
    /// runs: the bot is stuck in a loop, whatever the task thinks.
    /// </summary>
    public const int StuckTicks = 20 * 120;

    /// <summary>moving this far (blocks, straight line) from where the last progress was counts as progress.</summary>
    public const double StuckMoveDistance = 8;

    /// <summary>stuck again within this many ticks of the last time escalates (walk further, give up on more).</summary>
    public const int StuckEscalateTicks = 20 * 600;

    /// <summary>how far the bot walks away from a place it got stuck in, for each escalation step.</summary>
    public static readonly int[] StuckWalkAway = { 24, 48, 96 };

    // ------------------------------------------------------------------ steering (src/pathing/steering)

    /// <summary>headings tried each tick, spread evenly across the field either side of the target.</summary>
    public const int SteerRays = 25;

    /// <summary>how far ahead (blocks) each heading is checked for walls, drops and lava; and the probe's step.</summary>
    public const double SteerLookAhead = 3.0, SteerProbeStep = 0.25;

    /// <summary>a heading with less room than this (blocks) is not taken, unless the target is that close.</summary>
    public const double SteerMinClear = 0.6;

    /// <summary>
    /// weights of the steering scores (each 0..1): heading for the target, keeping last tick's heading, room to walk,
    /// staying on the planned path, missing other bodies. proximity dominates, so with nothing in the way the heading
    /// is the straight one; the rest only bend it.
    /// </summary>
    public const double SteerProximity = 3.0, SteerConformity = 0.6, SteerClearance = 1.2, SteerCorridor = 2.0, SteerCrowd = 1.6;

    /// <summary>how far off the path (blocks) a heading's look ahead points may get before the corridor score is 0.</summary>
    public const double SteerCorridorWidth = 0.9;

    /// <summary>bodies within this range (blocks) are steered around; and the gap (blocks) that scores as fully clear.</summary>
    public const double SteerCrowdRange = 4.0, SteerCrowdMargin = 0.6;

    /// <summary>field of view either side of the target (degrees): walking a path, and chasing without one.</summary>
    public const double SteerPathFov = 50, SteerChaseFov = 100;

    // ------------------------------------------------------------------ fighting players: running and finishing

    /// <summary>running from a player needs at least this head start (blocks); closer, a sprinting player catches us.</summary>
    public const double FleeHeadStart = 8;

    /// <summary>running, head for one of ours this close (blocks) rather than just away.</summary>
    public const double FleeToAllyRange = 40;

    /// <summary>a player this many of our hits from dead is finished off, not run from.</summary>
    public const int FinishHits = 2;

    /// <summary>no eating with a player not of ours this close (blocks), unless walled in.</summary>
    public const double NoEatNearEnemy = 10;

    /// <summary>
    /// a player's hardest hit on one of us counts as one of their weapons for this long (ms), swung every this many
    /// ticks (a sword's recharge: they crit and combo, so their best hit is about their usual one).
    /// </summary>
    public const long SeenHitMemoryMs = 10 * 60 * 1000;
    public const double SeenHitCooldown = 12;

    /// <summary>a route that wanted blocks we do not have stays a request for blocks this long (ticks), whatever goal comes next.</summary>
    public const int NeedBlocksTicks = 100;

    /// <summary>gathering with no blocks to stand on: extra cost (blocks of walking) for a block more than 3 above our feet.</summary>
    public const double GatherNoBlocksHighPenalty = 20;

    /// <summary>an unarmed hunter whose weapon run failed tries again after this (ticks), doubling each time up to the max.</summary>
    public const int ArmRetryTicks = 20 * 15, ArmRetryMaxTicks = 20 * 240;

    /// <summary>
    /// this many searches turned down as too long a swim within the window (ticks), with water over our head: swim
    /// straight up (for at most the escape time, ticks), looking this far up for the water.
    /// </summary>
    public const int FloodFailsToEscape = 3, FloodFailWindowTicks = 20 * 30, FloodEscapeTicks = 20 * 30, FloodScanUp = 24;

    // ------------------------------------------------------------------ food for the fleet

    /// <summary>food animal spots the fleet keeps between all of us; a spot one bot is walking to is its own this long (ms).</summary>
    public const int FleetAnimalSpots = 64, AnimalClaimMs = 2 * 60 * 1000;

    /// <summary>
    /// a bot that found no way to an animal: the fleet leaves the animals within this radius (blocks) of it alone for
    /// this long (ms), for any of us trying from within the second radius of where it tried (from elsewhere there may be a way).
    /// </summary>
    public const double NoWayAnimalRadius = 10, NoWayFromRadius = 40;
    public const int NoWayToAnimalMs = 5 * 60 * 1000;

    /// <summary>
    /// the herd at home: this many grown animals of a kind round home (within the range, blocks) are never killed, so
    /// there is always a pair to breed (a player's rule: never eat the last two). a starving bot may.
    /// </summary>
    public const int HerdKeep = 2;
    public const double HerdRange = 40;
    /// <summary>an animal fed to breed cannot breed again for 5 minutes (Animal.setInLove -> age 6000 ticks); a calf grows up in 20.</summary>
    public const int BreedCooldownMs = 5 * 60 * 1000 + 5000;
    /// <summary>at most this many animals of a kind round home before breeding stops (the rest is food).</summary>
    public const int HerdMax = 12;
    /// <summary>an animal tempted by the food in our hand follows within ~10 blocks; leading one home waits for it past this distance and gives up past the second.</summary>
    public const double LeadWait = 5, LeadLost = 9;

    /// <summary>
    /// thrifty walks (food runs, exploring, farm and herd work) do not sprint below this food level: sprinting costs
    /// 0.1 exhaustion a block (a hunger point every 40 blocks, a steak per 300 block search), walking costs nothing.
    /// </summary>
    public const int SprintThriftFood = 18;

    /// <summary>
    /// gearing up for a fight, the kit's food chore only sends us off hungry with less than this many hunger points
    /// carried (half of what the fight wants, never under this): a 30 point food trip mid gear-up lost a bot for minutes.
    /// </summary>
    public const int GearUpFoodFloor = 8;

    /// <summary>at or below this health with a player not of ours within the range (blocks), food trips start next to one of us.</summary>
    public const float HurtAloneHp = 10;
    public const double HurtEnemyRange = 48;

    /// <summary>this long (ticks) with the body overlapping a block (fallen gravel round the legs) and it is dug out.</summary>
    public const int InsideBlockTicks = 20;

    /// <summary>how much each new hit moves a player's usual hit (0..1).</summary>
    public const double SeenHitBlend = 0.3;

    // ------------------------------------------------------------------ taking a dead player's things

    /// <summary>
    /// a player's drops last 5 minutes (ItemEntity.LIFETIME 6000 ticks): a pile is worth going for a little less long
    /// than that (ms); at most this many of us go to one; a claim on one lasts this long (ms).
    /// </summary>
    public const long PileLifeMs = 4 * 60 * 1000 + 30 * 1000, PileClaimMs = 60 * 1000;
    public const int LootersPerPile = 2;

    /// <summary>deaths noted within this range (blocks); piles gone for within this range; picked up within this radius of the spot.</summary>
    public const double PileSeeRange = 64, PileGoRange = 64, PileRadius = 6;

    /// <summary>a pile with an enemy player standing within this many blocks of it is left until the fight is over.</summary>
    public const double PileEnemyClear = 8;

    /// <summary>
    /// when the squad goes in, a hunter further than the rally distance plus this (blocks) from the target is not part
    /// of the strike yet: it joins the others first.
    /// </summary>
    public const double StrikeJoinSlack = 12;

    // ------------------------------------------------------------------ sharing gear in the fleet

    /// <summary>a pile's bid: blocks away plus this many per point of kit we already have (see Coordinator.KitValue).</summary>
    public const double PileBidPerKit = 1.5;
    /// <summary>bids this fresh (ms) count when deciding who goes to a pile.</summary>
    public const long PileBidWindowMs = 5000;

    /// <summary>spare gear goes to teammates within this range (blocks); a hand-over is given up after this long (ticks).</summary>
    public const double GiveRange = 48;
    public const int GiveTimeoutTicks = 20 * 40;
    /// <summary>thrown from this close (blocks): a throw lands about two blocks out.</summary>
    public const double GiveThrowDistance = 2.5;
    /// <summary>how often (ticks) a hunter looks in its bag for spares to hand out; never with an enemy this close (blocks).</summary>
    public const int GiveCheckTicks = 20 * 10;
    public const double GiveEnemyClear = 24;
    /// <summary>a gift (promised or on the floor) is theirs for this long (ms); after that it is anyone's.</summary>
    public const long GiftLifeMs = 60 * 1000;

    // ------------------------------------------------------------------ the war (fleet strategy, see Coordinator.War)

    /// <summary>
    /// the strike goes in when the kitted bots beat the enemy group by this much (FightModel.Odds). higher than the
    /// planning margin: the fights of 2026-11-11 were 0-geared bots against 20-geared people, the model's "4 stone bots
    /// beat one iron player" lost every time. people crit, combo, retreat and come back; bots should not need luck.
    /// </summary>
    public const double AssaultMargin = 3.0;
    /// <summary>
    /// the margin against people seen in next to nothing (gear score under <see cref="WeakGear"/>, about stone): the early
    /// game, when crits and combos do not make up for three on one. the model's overrating of bots was against iron.
    /// </summary>
    public const double AssaultMarginWeak = 2.2, WeakGear = 6;
    /// <summary>never fewer kitted bots than this in a strike, and at least this many per enemy player.</summary>
    public const int AssaultMinBots = 3;
    public const double AssaultBotsPerEnemy = 2;
    /// <summary>a strike is called off when fewer than this share of the bots it started with are still standing and kitted.</summary>
    public const double AssaultBreakShare = 0.5;
    /// <summary>a bot counts as kitted for a strike with this much of the war kit (WarKit.Readiness, 1 = all of it).</summary>
    public const double ReadyShare = 0.85;
    /// <summary>and this many food points to heal with.</summary>
    public const int ReadyFood = 12;
    /// <summary>enemy players further than this from their base (blocks), or offline, leave it open for a raid.</summary>
    public const double RaidAwayDistance = 120;
    /// <summary>at most this many raiders at once (more only get in each other's way at the chests).</summary>
    public const int RaidersMax = 4;
    /// <summary>raiders turn back when an enemy player comes this close (blocks) and the odds are not ours.</summary>
    public const double RaidAbortRange = 40;
    /// <summary>a raided container is looked at again after this long (ms): people restock.</summary>
    public const long RaidAgainMs = 10 * 60 * 1000;
    /// <summary>beds in an enemy base are broken in a raid (their next death respawns them at world spawn, far away).</summary>
    public const bool RaidBreakBeds = true;
    /// <summary>a raid gives up after this long (ticks).</summary>
    public const int RaidTimeLimit = 20 * 60 * 6;

    /// <summary>
    /// enemy presence (seconds a player was seen there) a spot needs before the containers near it count as their base;
    /// the radius (blocks) a base covers.
    /// </summary>
    public const double BaseHeatSeconds = 45, BaseRadius = 28;
    /// <summary>a chest or bed this close to a bell is a village's (not a base, unless we see someone build there).</summary>
    public const double VillageRadius = 48;
    /// <summary>how often (ticks) a bot looks over the blocks around an enemy it can see for chests, furnaces and beds.</summary>
    public const int BaseScanTicks = 20 * 5;

    /// <summary>
    /// a bot that is not kitted (or not in the strike) falls back from an enemy player inside this range (blocks) when
    /// the odds where it stands are not ours, and stops once they are this far.
    /// </summary>
    public const double AvoidRange = 22, AvoidClear = 40;
    /// <summary>a fall back lasts at most this long (ticks) before the bot looks again.</summary>
    public const int AvoidTicks = 20 * 12;

    /// <summary>the scout follows at this distance band (blocks): close enough to see their kit, out of their sprint.</summary>
    public const double ScoutNear = 26, ScoutFar = 44;
    /// <summary>one bot scouts only when the fleet has at least this many (fewer, and every one of them is needed for kit).</summary>
    public const int ScoutMinFleet = 3;

    /// <summary>a bot in the war that has its kit gets this many iron ingots extra for teammates who do not.</summary>
    public const int SpareIronForMates = 9;

    // ------------------------------------------------------------------ the fleet's home

    /// <summary>enemies within this range (blocks) of our home are raiders: the bots near home (within the rally range) defend it.</summary>
    public const double HomeDefendRange = 40, HomeRallyRange = 160;
    /// <summary>a bot on the war works within this range of home (exploring turns back past it): the fleet stays one fleet.</summary>
    public const double LeashRadius = 220;
    /// <summary>the fleet's home is never founded closer than this to a known enemy base.</summary>
    public const double HomeEnemyClear = 150;
    /// <summary>an enemy base found this close to our home: the home moves (they walk past it every day). at most every so often.</summary>
    public const double HomeEnemyNear = 100;
    public const long HomeMoveEveryMs = 10 * 60 * 1000;
    /// <summary>
    /// the hideout: a room dug under the home (players see a hole at most), this deep below the surface, this many
    /// blocks across (odd) and tall; attempts before the home stays on the surface, and how long the beds wait for it.
    /// </summary>
    public const int HideoutDepth = 10, HideoutWidth = 7, HideoutHeight = 3, HideoutTries = 2, HideoutTorches = 4;
    public const long HideoutWaitMs = 10 * 60 * 1000;
    public const int HideoutErrandTicks = 20 * 60 * 8;
    /// <summary>the home is founded at least this far (blocks) from world spawn, or after this long (ms) wherever the farthest bot is.</summary>
    public const double HomeSpawnClear = 100;
    public const long HomeFoundWaitMs = 4 * 60 * 1000;
    /// <summary>a bot near home (blocks) with surplus puts it in the fleet stash; one that needs what the stash holds goes for it from this far.</summary>
    public const double StashDepositRange = 48, StashFetchRange = 300;
    /// <summary>how many food points a bot keeps on it (the rest goes in the stash for the others).</summary>
    public const int FoodKeepPoints = 40;
    /// <summary>a bot without a bed at home tries for one at most this often (ticks).</summary>
    public const int BedRetryTicks = 20 * 60 * 8;
    /// <summary>getting a bed and putting it at home is given up after this long (ticks), and tried again later.</summary>
    public const int BedErrandTicks = 20 * 180;
    /// <summary>a kitted bot gets a bow and arrows when the planner puts them under this many seconds.</summary>
    public const double ExtrasMaxSeconds = 360;
    /// <summary>kitted bots keep this much iron in the fleet stash (a spare kit: the next death re-kits in minutes) and this many food points.</summary>
    public const int StashIronTarget = 32, StashFoodTarget = 80;
    /// <summary>
    /// the fleet's farm: by water within this range of home (blocks), up to this many cells; one visit lasts at most
    /// this long (ticks), and the farmer comes back this often (wheat grows on its own between visits).
    /// </summary>
    public const double FarmRange = 24;
    /// (one water source keeps farmland wet 4 blocks out: a 9x9 square, 80 cells. a player's first farm.)
    public const int FarmCells = 48, FarmVisitTicks = 20 * 240, FarmEveryTicks = 20 * 240;
    /// <summary>seeds the farmer brings to a new plot (grass drops them one time in eight); the harvest brings the rest.</summary>
    public const int FarmStartSeeds = 16;
    /// <summary>how far above home (blocks) the farm looks for the ground: a home in a dug-out hideout farms on the surface over it.</summary>
    public const int FarmSurfaceScan = 30;
    /// <summary>no water by home: a water bucket is made for the farm only when the planner puts it under this many seconds (not an iron hunt).</summary>
    public const double FarmBucketMaxSeconds = 120;

    /// <summary>
    /// a player no bot of ours could find a way to is left alone this long (ms): no strike on them, the scout keeps
    /// an eye on them instead. they come back into play sooner by moving off that spot.
    /// </summary>
    public const int UnreachableMs = 3 * 60_000;

    /// <summary>
    /// ticks of "no way there" (path searches failing in a row, see Combat.Unreachable) before a hunter calls a
    /// player out of reach.
    /// </summary>
    public const int UnreachableTicks = 20 * 30;

    /// <summary>
    /// path cost (ticks) of standing in a teammate's cell or just above/below it in its column: enough that paths go
    /// round them and two bots never build one pillar, not so much that a mate in a one wide tunnel blocks it.
    /// </summary>
    public const double NavMateCellCost = 60;

    /// <summary>path cost (ticks) of a high, exposed cell (pillar top, narrow bridge) right beside a teammate.</summary>
    public const double NavMateExposedCost = 40;

    /// <summary>
    /// path cost (ticks) of a high, exposed cell within <see cref="NavFoeReach"/> of a player not of ours: one hit
    /// there is a fall. paths up to a platform then climb out of their reach and bridge in.
    /// </summary>
    public const double NavFoeExposedCost = 50;
    /// <summary>how near an enemy player an exposed cell is costly (their reach, plus a step and their knockback).</summary>
    public const double NavFoeReach = 4.5;

    /// <summary>
    /// ticks per block up the melee goal guesses for a player well above us (GoalMelee): about a pillar block's cost.
    /// over the real cost of stairs, so not admissible there; the path it finds can be a little worse, found far faster.
    /// </summary>
    public const double NavClimbEstimate = 16;

    /// <summary>
    /// an enemy's kit seen longer ago than this (ms) is out of date: the war plans for at least iron (WarKit.Full)
    /// from them instead.
    /// </summary>
    public const long KitStaleMs = 10 * 60_000;
}
