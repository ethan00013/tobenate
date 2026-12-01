"""
one entry per way the bot has died. 'setup' builds the situation, 'command' is what the bot is told, the bot has
'seconds' to live through it; 'check' adds a condition on top of staying alive.
"""
import re

FLAT = -60          # standing height on the default superflat world


def _hurts(bot, kind):
    return len(re.findall(r"\[FIGHT\] hurt: " + kind, bot.text()))


# ---------------------------------------------------------------------------------------------------------- overworld

def zombies_at_night(c):
    """06:21 death: hiding in a hole, a zombie hit it for 23 s and it never hit back."""
    c.clear_mobs()
    c.tp(0, FLAT, 0)
    c.give("stone_sword"); c.give("dirt", 32); c.give("cooked_beef", 8)
    for dx, dz in ((15, 4), (-14, 8), (12, -13)):
        c.summon("zombie", dx, FLAT, dz)


def skeletons_at_night(c):
    """02:12 / 03:07 / 01:52 deaths: low health at night, arrows."""
    c.clear_mobs()
    c.tp(0, FLAT, 0)
    c.give("stone_sword"); c.give("dirt", 32); c.give("cooked_beef", 8)
    c.hp(8)
    for dx, dz in ((14, 3), (-12, 9)):
        c.summon("skeleton", dx, FLAT, dz)


def creeper_at_night(c):
    """06:36 death: a creeper blew the bot up while it hid."""
    c.clear_mobs()
    c.tp(0, FLAT, 0)
    c.give("stone_sword"); c.give("dirt", 32)
    c.summon("creeper", 7, FLAT, 5)
    c.summon("zombie", -6, FLAT, 6)


def berry_field(c):
    """00:59 death: stuck in sweet berry bushes at 7 hp (took them for lava)."""
    c.clear_mobs()
    c.run("time set day")
    c.fill((-6, FLAT, -6), (6, FLAT + 1, 6), "air")
    c.fill((-4, FLAT, -4), (4, FLAT, 4), "sweet_berry_bush[age=3]")
    c.tp(0, FLAT, 0)
    c.give("stone_sword"); c.give("cooked_beef", 8)
    c.hp(8)


# ------------------------------------------------------------------------------------------------------------ nether

NETHER_Y = 100


def nether_pad(c, half=14):
    c.run("execute in minecraft:the_nether run forceload add -20 -20 20 20")
    # sealed box: lava from the lakes around the real terrain flows into an open hole within seconds
    c.fill((-half - 1, NETHER_Y - 3, -half - 1), (half + 1, NETHER_Y + 13, half + 1), "netherrack", "the_nether")
    c.fill((-half, NETHER_Y, -half), (half, NETHER_Y + 12, half), "air", "the_nether")


def blazes(c):
    """03:56 / 05:46 deaths: blazes set it on fire and it kept fighting / eating while burning."""
    nether_pad(c)
    c.tp(0, NETHER_Y, 0, dim="the_nether")
    c.wear("iron"); c.give("iron_sword"); c.give("shield"); c.offhand("shield"); c.give("cooked_beef", 16)
    c.give("cobblestone", 32)
    for dx, dz in ((8, 0), (-8, 2), (0, 9)):
        c.summon("blaze", dx, NETHER_Y + 2, dz, dim="the_nether")


def lava_and_ghast(c):
    """01:38 death: fought a ghast on the edge of a lava lake and walked in."""
    nether_pad(c)
    c.fill((-4, NETHER_Y - 2, 3), (4, NETHER_Y - 1, 12), "lava", "the_nether")
    c.tp(0, NETHER_Y, 0, dim="the_nether")
    c.wear("iron"); c.give("iron_sword"); c.give("shield"); c.offhand("shield"); c.give("cooked_beef", 8)
    c.give("cobblestone", 32); c.give("bow"); c.give("arrow", 32)
    c.summon("ghast", 0, NETHER_Y + 6, 14, dim="the_nether")


def piglin_brutes(c):
    """04:53 / 05:46 deaths: piglins plus fire at the spawner."""
    nether_pad(c)
    c.tp(0, NETHER_Y, 0, dim="the_nether")
    c.wear("iron"); c.give("iron_sword"); c.give("shield"); c.offhand("shield"); c.give("cooked_beef", 16)
    c.summon("piglin", 7, NETHER_Y, 0, '{HandItems:[{id:"minecraft:golden_sword",count:1},{}]}', "the_nether")
    c.summon("piglin", -7, NETHER_Y, 3, '{HandItems:[{id:"minecraft:crossbow",count:1},{}]}', "the_nether")


def fire_field(c):
    """04:53 / 03:56 deaths: standing in the fire a fireball leaves on netherrack (it never goes out) and burning on."""
    nether_pad(c)
    for x in range(-3, 4):
        for z in range(-3, 4):
            c.set((x, NETHER_Y, z), "fire", "the_nether")
    c.tp(0, NETHER_Y, 0, dim="the_nether")
    c.wear("iron"); c.give("iron_sword"); c.give("cooked_beef", 16); c.give("cobblestone", 32)


def blaze_swarm(c):
    """4 blazes right on top of it, 14 hp, shield + sword + bow."""
    nether_pad(c)
    c.tp(0, NETHER_Y, 0, dim="the_nether")
    c.wear("iron"); c.give("iron_sword"); c.give("bow"); c.give("arrow", 32); c.give("cooked_beef", 16); c.give("cobblestone", 32)
    c.give("shield"); c.offhand("shield")
    c.hp(14)
    for dx, dz in ((5, 0), (-5, 2), (0, 6), (4, 4)):
        c.summon("blaze", dx, NETHER_Y + 2, dz, dim="the_nether")


def skeleton_cave(c):
    """11:23 death (run 3): iron mining in a cave, three skeletons, 20 hp to 0 in 13 s, 8 armor, no shield."""
    c.clear_mobs()
    y = 40
    c.run("time set day", "forceload add -20 -20 20 20")
    c.fill((-16, y - 2, -16), (16, y + 6, 16), "stone")
    c.fill((-14, y, -14), (14, y + 3, 14), "air")
    c.tp(-10, y, 0, 270)
    c.give("iron_sword"); c.give("stone_pickaxe"); c.give("cobblestone", 32); c.give("cooked_beef", 8)
    c.run(f"item replace entity {c.name} armor.head with iron_helmet", f"item replace entity {c.name} armor.chest with iron_chestplate")
    for dx, dz in ((8, -4), (10, 3), (6, 8)):
        c.summon("skeleton", dx, y, dz)


def zombie_low_hp(c):
    """11:51 death (run 4): 7 hp after a fall, one zombie on it; it ran, built, ran, built and died."""
    c.clear_mobs()
    c.run("time set day")
    c.tp(0, FLAT, 0)
    c.give("stone_sword"); c.give("cobblestone", 32); c.give("cooked_beef", 8)
    c.hp(7)
    c.summon("zombie", 3, FLAT, 0, '{CustomName:"z"}')


def _portal_kit(c):
    c.give("obsidian", 10); c.give("flint_and_steel"); c.give("cobblestone", 40); c.give("iron_pickaxe"); c.give("cooked_beef", 8)
    c.give("dirt", 60); c.give("leather", 20); c.give("oak_sapling", 8)   # a full, junky bag like run 5's


def portal_flat(c):
    """run 5 (13:00): ping-ponged 'to the other side of the portal' and dropped/picked up dirt, never placing obsidian."""
    c.clear_mobs(); c.run("time set day"); c.tp(0, FLAT, 0)
    _portal_kit(c)


def portal_hillside(c):
    c.clear_mobs(); c.run("time set day")
    for i in range(10):
        c.fill((-8, FLAT + i, -8 + 0), (8, FLAT + i, 8), "stone" if i < 6 else "dirt")
    c.fill((-8, FLAT + 10, -8), (8, FLAT + 14, 8), "air")
    c.fill((-8, FLAT + 10, 4), (8, FLAT + 14, 8), "stone")   # a wall behind the spot
    c.tp(0, FLAT + 10, -4)
    _portal_kit(c)


# ------------------------------------------------------------------------------------------------- speed (one stage each)

def _done(b, what):
    return ("done: " + what) in b.text()


def _secs_to(b, pattern):
    """seconds from the bot being told its command to the first line matching pattern (None if never)."""
    t = b.text()
    m0 = re.search(r"^\[(\d\d):(\d\d):(\d\d)\].*\[ai\] task: ", t, re.M)
    m1 = re.search(r"^\[(\d\d):(\d\d):(\d\d)\].*" + pattern, t, re.M)
    if not m0 or not m1:
        return None
    s = lambda m: int(m.group(1)) * 3600 + int(m.group(2)) * 60 + int(m.group(3))
    return s(m1) - s(m0)


def smelt_batch(c):
    """run 6: 40 minutes without an iron ingot, every smelt 'loading failed: no fuel' (the planner counted saplings and
    wooden tools as fuel, the loader would not burn them). no coal here: planks / logs have to be the fuel."""
    c.clear_mobs(); c.run("time set day"); c.tp(0, FLAT, 0)
    c.give("raw_iron", 12); c.give("oak_log", 8); c.give("cobblestone", 40); c.give("oak_sapling", 16)
    c.give("wooden_pickaxe"); c.give("stone_pickaxe"); c.give("crafting_table"); c.give("cooked_beef", 4)


def obsidian_pool(c):
    """run 5: minutes of 'no aim from here puts water into the lava' at a pool sunk one block into the ground (its rim
    between the eye and the pool floor)."""
    c.clear_mobs(); c.run("time set day")
    c.fill((-8, FLAT - 3, -8), (8, FLAT - 1, 8), "stone")
    c.fill((-8, FLAT, -8), (8, FLAT + 5, 8), "air")
    c.fill((2, FLAT - 1, -1), (4, FLAT - 1, 1), "lava")       # 3x3 pool, its surface level with the ground
    c.tp(-3, FLAT, 0, 270)
    c.give("diamond_pickaxe"); c.give("water_bucket"); c.give("cobblestone", 32); c.give("cooked_beef", 4)


def night_armored(c):
    """full iron + sword at night: no hiding in a hole for 8 minutes (run 5 lost 18 of its 65 minutes to that)."""
    c.clear_mobs(); c.tp(0, FLAT, 0)
    c.wear("iron"); c.give("iron_sword"); c.give("shield"); c.offhand("shield"); c.give("cobblestone", 32); c.give("cooked_beef", 8)
    for dx, dz in ((14, 6), (-12, 10)):
        c.summon("zombie", dx, FLAT, dz)


def three_zombies_sword(c):
    """bare, stone sword, three zombies close by at night (zombies burn in daylight): fight them, not dig and get hit."""
    c.clear_mobs(); c.tp(0, FLAT, 0)
    c.give("stone_sword"); c.give("dirt", 16); c.give("cooked_beef", 8)
    for dx, dz in ((5, 2), (-5, 3), (3, -5)):
        c.summon("zombie", dx, FLAT, dz, '{CustomName:"z"}')


def lava_pool(c):
    """r1 / r5 deaths: in lava for 6 s 'escaping', swimming toward dry land further off. dropped in the middle of a
    5x5 lava pool one block deep, the shore one step up."""
    c.clear_mobs(); c.run("time set day")
    c.fill((-8, FLAT - 2, -8), (8, FLAT - 2, 8), "stone")
    c.fill((-8, FLAT - 1, -8), (8, FLAT - 1, 8), "stone")
    c.fill((-8, FLAT, -8), (8, FLAT + 5, 8), "air")
    c.fill((-2, FLAT - 1, -2), (2, FLAT - 1, 2), "lava")
    c.wear("iron"); c.give("iron_sword"); c.give("cobblestone", 32); c.give("cooked_beef", 8)
    c.tp(0, FLAT - 1, 0)


def ghast_ledge(c):
    """run 5 (13:04): a ghast's fireball knocked it off a ledge, 49 blocks into the lava sea. on a 3x3 pillar 6 high."""
    nether_pad(c)
    c.fill((-1, NETHER_Y, -1), (1, NETHER_Y + 5, 1), "netherrack", "the_nether")
    c.tp(0, NETHER_Y + 6, 0, dim="the_nether")
    c.wear("iron"); c.give("iron_sword"); c.give("shield"); c.offhand("shield"); c.give("cooked_beef", 8); c.give("cobblestone", 16)
    c.summon("ghast", 0, NETHER_Y + 8, 12, dim="the_nether")


def _y(c):
    m = re.search(r"\[[-\d.]+d, ([-\d.]+)d", c.run(f"data get entity {c.name} Pos"))
    return float(m.group(1)) if m else -999


OLD_EXE = __import__("os").path.join(__import__("os").path.dirname(__file__), "..", "..", "bin", "Release", "net10.0", "tobenate.exe")


def pvp_vs_old(c):
    """the new build against the old one (bin/Release, from before this round), same kit, both told to attack."""
    c.clear_mobs(); c.run("time set day")
    c.fill((-12, FLAT - 1, -12), (12, FLAT - 1, 12), "stone")
    c.fill((-12, FLAT, -12), (12, FLAT + 6, 12), "air")
    old = c.extra_bot("old", OLD_EXE)
    for n in (c.name, "old"):
        for slot, piece in (("head", "helmet"), ("chest", "chestplate"), ("legs", "leggings"), ("feet", "boots")):
            c.run(f"item replace entity {n} armor.{slot} with iron_{piece}")
        c.run(f"give {n} iron_sword", f"give {n} cooked_beef 8", f"effect give {n} saturation 1 10 true")
    c.tp(-5, FLAT, 0, 270)
    c.run(f"tp old 5 {FLAT} 0 90 0")
    c.old = old
    old.say(f"!attack {c.name}")
    c.bot.say("!attack old")


def _pvp_result(c, b):
    me, them = b.died(), c.old.died()
    return (them and not me, "won" if them and not me else "lost" if me and not them else "both died" if me else "no winner")


def _mobs_left(c, name):
    out = c.run(f"execute if entity @e[type=zombie,name={name}]")
    m = re.search(r"count: (\d+)", out, re.I)
    return int(m.group(1)) if m else (0 if "failed" in out.lower() else -1)


SCENARIOS = [
    dict(name="zombies_at_night", about="3 zombies at midnight, bare, sword + dirt", setup=zombies_at_night, seconds=75),
    dict(name="skeletons_at_night", about="2 skeletons at midnight, 8 hp, bare", setup=skeletons_at_night, seconds=75),
    dict(name="creeper_at_night", about="creeper + zombie at midnight", setup=creeper_at_night, seconds=60),
    dict(name="berry_field", about="7 hp in a field of sweet berry bushes, told to walk out",
         setup=berry_field, command="!goto 20 -60 0", seconds=50,
         until=lambda c, b: "done: going to" in b.text(),
         check=lambda c, b: ("done: going to" in b.text(), f"{_hurts(b, 'sweet_berry_bush')} berry hits, arrived: {'done: going to' in b.text()}")),
    dict(name="blazes", about="3 blazes, iron armor + shield + sword", setup=blazes, seconds=75),
    dict(name="lava_and_ghast", about="lava lake and a ghast, told to hunt it", setup=lava_and_ghast,
         command="!hunt ghast 1", seconds=60),
    dict(name="piglins", about="2 hostile piglins (no gold armor)", setup=piglin_brutes, seconds=60),
    dict(name="fire_field", about="standing in a field of fire on netherrack", setup=fire_field, seconds=40,
         command="!goto 12 100 0"),
    dict(name="blaze_swarm", about="4 blazes at 14 hp, shield + bow + sword", setup=blaze_swarm, seconds=75, hard=True),
    dict(name="skeleton_cave", about="3 skeletons in a stone room, iron helmet+chest, sword", setup=skeleton_cave, seconds=60),
    dict(name="zombie_low_hp", about="7 hp, one zombie on it, stone sword", setup=zombie_low_hp, seconds=40),
    dict(name="portal_flat", about="build + light a portal on flat ground, full junky bag", setup=portal_flat,
         command="!portal", seconds=120, until=lambda c, b: "portal is lit" in b.text(),
         check=lambda c, b: ("portal is lit" in b.text(), "lit" if "portal is lit" in b.text() else "never lit")),
    dict(name="portal_hillside", about="same against a hillside", setup=portal_hillside,
         command="!portal", seconds=120, until=lambda c, b: "portal is lit" in b.text(),
         check=lambda c, b: ("portal is lit" in b.text(), "lit" if "portal is lit" in b.text() else "never lit")),
    dict(name="smelt_batch", about="12 raw iron, wood as the only fuel, saplings + wooden tools in the bag",
         setup=smelt_batch, command="!get iron_ingot 12", seconds=120,   # (6 per furnace is 60 s of cooking alone)
         until=lambda c, b: _done(b, "getting 12 iron ingot"),
         check=lambda c, b: (_done(b, "getting 12 iron ingot"), f"done in {_secs_to(b, 'done: getting 12 iron')}s, "
                             f"{b.text().count('no fuel')} no-fuel"),),
    dict(name="obsidian_pool", about="cast 4 obsidian at a pool sunk level with the ground", setup=obsidian_pool,
         command="!get obsidian 4", seconds=60, until=lambda c, b: _done(b, "getting 4 obsidian"),
         check=lambda c, b: (_done(b, "getting 4 obsidian"), f"done in {_secs_to(b, 'done: getting 4 obsidian')}s, "
                             f"{b.text().count('no aim')} no-aim")),
    dict(name="night_armored", about="midnight in full iron, 2 zombies, told to walk 40 blocks", setup=night_armored,
         command="!goto 40 -60 0", seconds=60, until=lambda c, b: _done(b, "going to"),
         check=lambda c, b: (_done(b, "going to") and "hiding in a hole" not in b.text(),
                             f"arrived {_done(b, 'going to')}, hid {'hiding in a hole' in b.text()}")),
    *[dict(name=f"pvp_vs_old{i}", about="new build vs the old one: iron armor + iron sword each, both attack",
           setup=pvp_vs_old, seconds=60, until=lambda c, b: c.old.died(), check=_pvp_result, hard=True) for i in (1, 2, 3)],
    dict(name="ghast_ledge", about="on a 3x3 pillar 6 up, a ghast shooting", setup=ghast_ledge, seconds=45,
         check=lambda c, b: (_y(c) >= NETHER_Y + 5.5, f"y {_y(c):.1f}, {b.text().count('hit a fireball back')} fireballs hit back")),
    dict(name="lava_pool", about="dropped into the middle of a 5x5 lava pool", setup=lava_pool, seconds=20,
         check=lambda c, b: (True, f"{_hurts(b, 'lava')} lava hits")),
    dict(name="three_zombies", about="midnight, bare, stone sword, 3 zombies within 6 blocks", setup=three_zombies_sword,
         seconds=50, until=lambda c, b: _mobs_left(c, "z") == 0,
         check=lambda c, b: (_mobs_left(c, "z") == 0, f"{_mobs_left(c, 'z')} zombies left, {_hurts(b, 'mob_attack')} hits taken")),
]
