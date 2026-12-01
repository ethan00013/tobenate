"""
war scenarios (!war / !hunt all) on the scenario harness's superflat server: a fleet process (our bots) against an
enemy process (a bot that is not one of ours, standing in for a player).

run:  cd bot && dotnet build -c Release && python -I tools/scenarios/wartests.py [name ...]
      (set TOBENATE_EXE to another tobenate.exe to test that build)
logs: work/scenario/war/<test>/run.log
"""
import json, os, re, subprocess, sys, time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import harness
from harness import Server, PORT, BOT_EXE, SERVER_DIR

HERE = os.path.join(SERVER_DIR, "war")
EXE = BOT_EXE
FLAT = -60
WEB = [8300]


class Proc:
    """a bot process with a fleet of its own (its own folder: fleet.json, intel.json, home.json)."""

    def __init__(self, tag, names, kit_dir):
        self.dir = os.path.join(HERE, "wt", tag)
        os.makedirs(self.dir, exist_ok=True)
        for f in ("intel.json", "home.json"):
            p = os.path.join(self.dir, f)
            if os.path.exists(p):
                os.remove(p)
        bots = [dict(Name=n, Host="127.0.0.1", Port=PORT, ViewDistance=6, AutoGoal="", GearProfile="safe", Wanted=True) for n in names]
        json.dump({"Bots": bots}, open(os.path.join(self.dir, "fleet.json"), "w"))
        WEB[0] += 1
        self.names = names
        self.path = os.path.join(self.dir, "run.log")
        self.log = open(self.path, "w", encoding="utf-8", errors="replace")
        self.p = subprocess.Popen([EXE, "--fleet", os.path.join(self.dir, "fleet.json"), "--web-port", str(WEB[0]), "--ai-debug", "--fresh"],
                                  stdin=subprocess.PIPE, stdout=self.log, stderr=subprocess.STDOUT, text=True, cwd=self.dir)

    def say(self, line):
        self.p.stdin.write(line + "\n")
        self.p.stdin.flush()

    def text(self):
        self.log.flush()
        with open(self.path, encoding="utf-8", errors="replace") as f:
            return f.read()

    def wait(self, pattern, timeout):
        end = time.time() + timeout
        while time.time() < end:
            if re.search(pattern, self.text()):
                return True
            time.sleep(0.5)
        return False

    def joined(self, timeout=90):
        end = time.time() + timeout
        while time.time() < end:
            if self.text().count("loaded into the world") >= len(self.names):
                return True
            time.sleep(0.5)
        return False

    def stop(self):
        try:
            self.p.kill()
        except Exception:
            pass
        self.log.close()


def kit(r, name, armor="iron", sword="iron_sword", shield=True, food=24):
    r(f"clear {name}", f"effect clear {name}")
    if armor:
        for slot, piece in (("head", "helmet"), ("chest", "chestplate"), ("legs", "leggings"), ("feet", "boots")):
            r(f"item replace entity {name} armor.{slot} with {armor}_{piece}")
    if sword:
        r(f"give {name} {sword} 1")
    if shield:
        r(f"item replace entity {name} weapon.offhand with shield")
    r(f"give {name} stone_axe 1", f"give {name} iron_pickaxe 1", f"give {name} cooked_beef {food}", f"give {name} cobblestone 32")


def flat_area(r, x0, z0, x1, z1):
    for x in range(x0, x1, 32):
        for z in range(z0, z1, 32):
            r(f"fill {x} -63 {z} {min(x + 31, x1)} -62 {min(z + 31, z1)} dirt",
              f"fill {x} -61 {z} {min(x + 31, x1)} -61 {min(z + 31, z1)} grass_block",
              f"fill {x} -60 {z} {min(x + 31, x1)} -41 {min(z + 31, z1)} air",
              f"fill {x} -40 {z} {min(x + 31, x1)} -21 {min(z + 31, z1)} air")   # (sky platforms of earlier tests too)


def build_base(r, bx, bz):
    """an enemy base: a chest of iron and diamonds, a barrel with a sword, a furnace with ingots done, a bed."""
    r(f"setblock {bx} {FLAT} {bz} chest" + '{Items:[{Slot:0b,id:"minecraft:iron_ingot",count:20},{Slot:1b,id:"minecraft:diamond",count:5},'
      '{Slot:2b,id:"minecraft:iron_chestplate",count:1},{Slot:3b,id:"minecraft:cooked_beef",count:12},{Slot:4b,id:"minecraft:dirt",count:40}]}')
    r(f"setblock {bx + 3} {FLAT} {bz} barrel" + '{Items:[{Slot:0b,id:"minecraft:iron_sword",count:1},{Slot:1b,id:"minecraft:iron_leggings",count:1}]}')
    r(f"setblock {bx} {FLAT} {bz + 3} furnace" + '{Items:[{Slot:2b,id:"minecraft:iron_ingot",count:8},{Slot:1b,id:"minecraft:coal",count:5}]}')
    r(f"setblock {bx + 4} {FLAT} {bz + 4} red_bed[part=foot,facing=east]", f"setblock {bx + 5} {FLAT} {bz + 4} red_bed[part=head,facing=east]")
    r(f"setblock {bx - 2} {FLAT} {bz + 2} crafting_table")


def items_in(r, x, y, z):
    out = r(f"data get block {x} {y} {z} Items")
    return sum(int(c) for c in re.findall(r"count: (\d+)", out)), out


# ------------------------------------------------------------------------------------------------ scenarios

def raid(r):
    """the enemy hangs around its base, logs off; the fleet should go and empty it and break the bed."""
    flat_area(r, -20, -20, 100, 40)
    build_base(r, 70, 0)
    enemy = Proc("raid_enemy", ["redking"], None)
    fleet = Proc("raid_fleet", ["wr1", "wr2", "wr3"], None)
    try:
        if not enemy.joined() or not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        for n in fleet.names:
            kit(r, n, armor=None, sword="stone_sword", shield=False)
        r("tp wr1 0 -60 0", "tp wr2 2 -60 2", "tp wr3 -2 -60 2", "tp redking 71 -60 1", "time set day", "gamerule advance_time false")
        kit(r, "redking", armor="iron")
        fleet.say("!war")
        # the enemy is at home for a while (heat), walking about a little
        t0 = time.time()
        while time.time() - t0 < 70:
            r(f"tp redking {70 + int((time.time() - t0) % 5)} -60 {1 + int((time.time() - t0) % 3)}")
            time.sleep(5)
        enemy.stop()
        r("kick redking")
        ok = fleet.wait(r"raid over|RAID ", 240)
        chest, _ = items_in(r, 70, FLAT, 0)
        barrel, _ = items_in(r, 73, FLAT, 0)
        furnace, _ = items_in(r, 70, FLAT, 3)
        bed = r(f"execute if block 74 {FLAT} 4 red_bed").strip()
        msg = f"raid line {ok}; left: chest {chest} (40 dirt was junk), barrel {barrel}, furnace {furnace}; bed {'still there' if 'passed' in bed else 'broken'}"
        return ok and chest <= 40 and barrel == 0 and furnace == 0 and 'passed' not in bed, msg
    finally:
        fleet.stop()
        enemy.stop()


def assault(r):
    """four kitted bots, one enemy in iron: they should gather and go in together, kill, and take the loot."""
    flat_area(r, -40, -40, 60, 40)
    enemy = Proc("as_enemy", ["blueknight"], None)
    fleet = Proc("as_fleet", ["wa1", "wa2", "wa3", "wa4"], None)
    try:
        if not enemy.joined() or not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        for n in fleet.names:
            kit(r, n)
        kit(r, "blueknight")
        r("tp wa1 0 -60 0", "tp wa2 3 -60 0", "tp wa3 0 -60 3", "tp wa4 3 -60 3", "tp blueknight 40 -60 10", "time set day")
        fleet.say("!war")
        enemy.say("!war")   # (it fights back as a fleet of one)
        ok = fleet.wait(r"gg blueknight|KILL blueknight", 150)
        took = fleet.wait(r"taking blueknight's things", 30) if ok else False
        t = fleet.text()
        deaths = len(re.findall(r"<wa\d> died at", t))
        mode = "assault" if "-> Assault" in t else "no assault"
        return ok, f"{mode}; killed {ok}; looted {took}; our deaths {deaths}"
    finally:
        fleet.stop()
        enemy.stop()


def fallback(r):
    """two bots in stone, an enemy in iron comes at them: no running in (fall back), fight only once caught."""
    flat_area(r, -60, -40, 60, 40)
    enemy = Proc("fb_enemy", ["ironman"], None)
    fleet = Proc("fb_fleet", ["wf1", "wf2"], None)
    try:
        if not enemy.joined() or not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        for n in fleet.names:
            kit(r, n, armor=None, sword="stone_sword", shield=False)
        kit(r, "ironman")
        r("tp wf1 0 -60 0", "tp wf2 2 -60 0", "tp ironman 30 -60 0", "time set day")
        fleet.say("!war")
        time.sleep(4)
        enemy.say("!attack wf1")
        time.sleep(45)
        t = fleet.text()
        fell = len(re.findall(r"falling back", t))
        charged = len(re.findall(r"fighting ironman: (they came close|\d of us here)", t))
        return fell > 0 and charged == 0, f"fall backs {fell}; charged in {charged}; fought when caught {len(re.findall('they.re on me', t))}"
    finally:
        fleet.stop()
        enemy.stop()


def defend(r):
    """three kitted bots at their home, an enemy walks in: they defend it together."""
    flat_area(r, -40, -40, 60, 40)
    enemy = Proc("df_enemy", ["intruder"], None)
    fleet = Proc("df_fleet", ["wd1", "wd2", "wd3"], None)
    try:
        if not enemy.joined() or not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        for n in fleet.names:
            kit(r, n, armor="iron")
        kit(r, "intruder", armor="iron")
        r("tp wd1 0 -60 0", "tp wd2 2 -60 0", "tp wd3 0 -60 2", "tp intruder 50 -60 30", "time set day")
        fleet.say("!war")
        if not fleet.wait(r"founded the fleet's home", 30):
            return False, "no home founded"
        time.sleep(5)
        r("tp intruder 20 -60 10")
        ok = fleet.wait(r"-> Defend|at our base|-> Assault", 40)
        killed = fleet.wait(r"gg intruder|KILL intruder", 90)
        return ok and killed, f"defend mode {ok}; killed {killed}"
    finally:
        fleet.stop()
        enemy.stop()


def outnumbered(r):
    """three kitted bots, two enemies in iron together: the odds are not ours, so no strike, and nobody of ours dies."""
    flat_area(r, -50, -40, 60, 40)
    enemy = Proc("on_enemy", ["ironA", "ironB"], None)
    fleet = Proc("on_fleet", ["wo1", "wo2", "wo3"], None)
    try:
        if not enemy.joined() or not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        for n in fleet.names:
            kit(r, n)
        for n in enemy.names:
            kit(r, n, armor="diamond", sword="diamond_sword")
        r("tp wo1 0 -60 0", "tp wo2 2 -60 0", "tp wo3 0 -60 2", "tp ironA 35 -60 0", "tp ironB 36 -60 2", "time set day")
        fleet.say("!war")
        time.sleep(50)
        t = fleet.text()
        assault = "-> Assault" in t
        deaths = len(re.findall(r"<wo\d> died at", t))
        return not assault and deaths == 0, f"assault started {assault}; deaths {deaths}; plan: {re.findall(r'getting kitted: [^\n]*', t)[-1:] }"
    finally:
        fleet.stop()
        enemy.stop()


def share(r):
    """one bot carries a spare iron chestplate and iron, the other has nothing: the spare goes over and gets worn."""
    flat_area(r, -30, -30, 30, 30)
    fleet = Proc("sh_fleet", ["ws1", "ws2"], None)
    try:
        if not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        kit(r, "ws1")
        r("give ws1 iron_chestplate 1", "give ws1 iron_leggings 1", "give ws1 iron_ingot 20")
        r("clear ws2", "give ws2 stone_sword 1", "give ws2 cooked_beef 20")
        r("tp ws1 0 -60 0", "tp ws2 10 -60 0", "time set day")
        fleet.say("!war")
        end = time.time() + 90
        got = ""
        while time.time() < end:
            got = r("data get entity ws2 equipment")
            if "iron_chestplate" in got and "iron_leggings" in got:
                break
            time.sleep(3)
        inv = r("data get entity ws2 Inventory")
        iron = sum(int(c) for c in re.findall(r'count: (\d+), id: "minecraft:iron_ingot"', inv))
        ok = "iron_chestplate" in got
        return ok, f"ws2 wears chestplate {ok}, leggings {'iron_leggings' in got}; iron ingots got {iron}"
    finally:
        fleet.stop()


def stash(r):
    """a bot at home with spare diamonds, gold and food: it makes the fleet's stash and puts them in."""
    flat_area(r, -30, -30, 30, 30)
    fleet = Proc("st_fleet", ["wt1", "wt2"], None)
    try:
        if not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        for n in fleet.names:
            kit(r, n)
        r("give wt1 diamond 6", "give wt1 gold_ingot 9", "give wt1 cooked_beef 40", "give wt1 chest 1")
        r("tp wt1 0 -60 0", "tp wt2 2 -60 0", "time set day")
        fleet.say("!war")
        ok = fleet.wait(r"put \d+ things in the fleet stash", 120)
        home = json.load(open(os.path.join(fleet.dir, "home.json"))) if os.path.exists(os.path.join(fleet.dir, "home.json")) else []
        return ok, f"deposit {ok}; home.json stash: {home[0]['Stash'] if home else None}"
    finally:
        fleet.stop()


def conquest(r):
    """the whole story: an enemy lives at his base; four kitted bots go in, kill him, and empty the base while he respawns."""
    flat_area(r, -20, -40, 110, 40)
    build_base(r, 80, 0)
    enemy = Proc("cq_enemy", ["baron"], None)
    fleet = Proc("cq_fleet", ["wc1", "wc2", "wc3", "wc4"], None)
    try:
        if not enemy.joined() or not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        for n in fleet.names:
            kit(r, n)
        kit(r, "baron")
        r("tp wc1 0 -60 0", "tp wc2 2 -60 0", "tp wc3 0 -60 2", "tp wc4 2 -60 2", "tp baron 81 -60 1", "time set day")
        r("setworldspawn 400 -60 400")   # (his respawn is far away, as if his bed were broken)
        # he lives there: the fleet sees him at home for a while (heat) before the war starts
        t0 = time.time()
        while time.time() - t0 < 55:
            r(f"tp baron {80 + int((time.time() - t0) % 4)} -60 {1 + int((time.time() - t0) % 3)}")
            time.sleep(4)
        fleet.say("!war")
        killed = fleet.wait(r"gg baron|KILL baron", 150)
        raided = fleet.wait(r"RAID baron", 150) if killed else False
        end = time.time() + 60
        chest, _ = items_in(r, 80, FLAT, 0)
        while raided and chest > 40 and time.time() < end:   # (the other raiders are still at the chest and barrel)
            time.sleep(2)
            chest, _ = items_in(r, 80, FLAT, 0)
        t = fleet.text()
        return killed and raided and chest <= 40, f"killed {killed}; raided {raided}; chest left {chest}; modes {re.findall(r'\[war\] (\w+ -> \w+)', t)}"
    finally:
        fleet.stop()
        enemy.stop()


def farm(r):
    """a kitted bot at home with a pond: it makes a hoe, tills, plants, harvests the ripe wheat and bakes bread."""
    flat_area(r, -30, -30, 30, 30)
    r("setblock 6 -61 0 water", "setblock 6 -61 1 water")
    # three ripe plants by the water (the harvest and the bread)
    for z in (-1, 2, 3):
        r(f"setblock 5 -61 {z} farmland", f"setblock 5 -60 {z} wheat[age=7]")
    fleet = Proc("fm_fleet", ["wfa1"], None)
    try:
        if not fleet.joined():
            return False, "bot did not join"
        time.sleep(3)
        kit(r, "wfa1")
        r("give wfa1 oak_log 16", "give wfa1 wheat_seeds 8", "give wfa1 cooked_beef 40", "tp wfa1 0 -60 0", "time set day")
        fleet.say("!war")
        fleet.wait(r"tended the farm|tending the farm failed", 200)
        n = 0
        for dx in range(-4, 5):
            for dz in range(-4, 5):
                if "passed" in r(f"execute if block {6 + dx} -60 {dz} wheat"):
                    n += 1
        inv = r("data get entity wfa1 Inventory")
        bread = "bread" in inv or "wheat\"" in inv or "bread" in fleet.text()
        t = fleet.text()
        last = re.findall(r"tended the farm.*|farm failed.*", t)[-1:]
        return n >= 6 and bread, f"wheat plants now {n}; bread {bread}; {last}"
    finally:
        fleet.stop()


TESTS = {"farm": farm, "conquest": conquest, "raid": raid, "assault": assault, "fallback": fallback, "defend": defend, "outnumbered": outnumbered, "share": share, "stash": stash}

def feed(r):
    """one bot starving with nothing to eat, a teammate with plenty: the food is brought over."""
    flat_area(r, -30, -30, 30, 30)
    fleet = Proc("fd_fleet", ["wfd1", "wfd2"], None)
    try:
        if not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        kit(r, "wfd1", food=60)
        kit(r, "wfd2", food=0)
        r("clear wfd2 cooked_beef", "effect give wfd2 hunger 20 255 true", "tp wfd1 0 -60 0", "tp wfd2 20 -60 0", "time set day")
        time.sleep(8)
        r("effect clear wfd2")
        fleet.say("!war")
        got = fleet.wait(r"gave cooked_beef to wfd2", 90)
        return got, f"food brought {got}"
    finally:
        fleet.stop()


TESTS["feed"] = feed


def runaway(r):
    """two players in iron are seen near the fleet, then run 400 blocks off: six kitted bots find them (locator bar) and kill one."""
    flat_area(r, -40, -40, 60, 40)
    enemy = Proc("ra_enemy", ["runA", "runB"], None)
    fleet = Proc("ra_fleet", [f"wr{i}" for i in range(1, 7)], None)
    try:
        if not enemy.joined() or not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        for i, n in enumerate(fleet.names):
            kit(r, n)
            r(f"tp {n} {i % 3 * 2} -60 {i // 3 * 2}")
        for n in enemy.names:
            kit(r, n)
        r("tp runA 30 -60 0", "tp runB 31 -60 2", "time set day")
        fleet.say("!war")
        time.sleep(10)   # (seen: their kit is known)
        r("tp runA 400 -60 40", "tp runB 402 -60 42")
        enemy.say("!war")
        killed = fleet.wait(r"gg run[AB]|KILL run[AB]", 300)
        t = fleet.text()
        return killed, f"killed {killed}; modes {re.findall(r'\[war\] (\w+ -> \w+)', t)}; locator lines {len(re.findall('locator', t))}"
    finally:
        fleet.stop()
        enemy.stop()


def sky_platform(r, x, y, z, half=3, rail=False):
    r(f"fill {x - half} {y} {z - half} {x + half} {y} {z + half} cobblestone")
    if rail:
        r(f"fill {x - half} {y + 1} {z - half} {x + half} {y + 1} {z + half} oak_fence",
          f"fill {x - half + 1} {y + 1} {z - half + 1} {x + half - 1} {y + 1} {z + half - 1} air")


def skybase(r):
    """a player sits on a platform 30 blocks up with no way up: four kitted bots must get up there and kill him."""
    flat_area(r, -40, -40, 80, 40)
    sky_platform(r, 40, -30, 0, rail=True)
    enemy = Proc("sk_enemy", ["skyman"], None)
    fleet = Proc("sk_fleet", ["wk1", "wk2", "wk3", "wk4"], None)
    try:
        if not enemy.joined() or not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        for n in fleet.names:
            kit(r, n)
            r(f"give {n} cobblestone 64")
        kit(r, "skyman", armor="iron", shield=False)
        r("tp wk1 0 -60 0", "tp wk2 2 -60 0", "tp wk3 0 -60 2", "tp wk4 2 -60 2", "tp skyman 40 -29 0", "time set day")
        fleet.say("!war")
        killed = fleet.wait(r"gg skyman|KILL skyman", 240)
        t = fleet.text()
        return killed, f"killed {killed}; modes {re.findall(r'\[war\] (\w+ -> \w+)', t)}; last hunt lines {re.findall(r'hunting skyman[^\n]*', t)[-2:]}"
    finally:
        fleet.stop()
        enemy.stop()


def skyraid(r):
    """the base is up in the sky (chest and furnace on a platform 25 up), the owner offline: the raid gets up there."""
    flat_area(r, -20, -40, 100, 40)
    sky_platform(r, 70, -35, 0, half=4)
    r('setblock 70 -34 0 chest{Items:[{Slot:0b,id:"minecraft:iron_ingot",count:20},{Slot:1b,id:"minecraft:diamond",count:5}]}',
      'setblock 72 -34 0 furnace{Items:[{Slot:2b,id:"minecraft:iron_ingot",count:8}]}',
      "setblock 70 -34 2 crafting_table", "setblock 68 -34 2 red_bed[part=foot,facing=east]", "setblock 69 -34 2 red_bed[part=head,facing=east]")
    enemy = Proc("sr_enemy", ["cloudking"], None)
    fleet = Proc("sr_fleet", ["wq1", "wq2", "wq3"], None)
    try:
        if not enemy.joined() or not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        for n in fleet.names:
            kit(r, n)
            r(f"give {n} cobblestone 64")
        r("tp wq1 0 -60 0", "tp wq2 2 -60 0", "tp wq3 0 -60 2", "tp cloudking 71 -34 1", "time set day")
        kit(r, "cloudking", armor="iron")
        fleet.say("!war")
        t0 = time.time()
        while time.time() - t0 < 70:
            r(f"tp cloudking {70 + int((time.time() - t0) % 3)} -34 {1 + int((time.time() - t0) % 2)}")
            time.sleep(5)
        enemy.stop()
        r("kick cloudking")
        ok = fleet.wait(r"raid over|RAID ", 240)
        end = time.time() + 60
        chest, _ = items_in(r, 70, -34, 0)
        while chest > 0 and time.time() < end:
            time.sleep(3)
            chest, _ = items_in(r, 70, -34, 0)
        furnace, _ = items_in(r, 72, -34, 0)
        return ok and chest == 0 and furnace == 0, f"raid line {ok}; chest left {chest}; furnace left {furnace}"
    finally:
        fleet.stop()
        enemy.stop()


def bunker(r):
    """a player walled in a cobblestone box: the bots dig in and kill him."""
    flat_area(r, -40, -40, 80, 40)
    r("fill 38 -61 -2 42 -57 2 cobblestone", "fill 39 -60 -1 41 -58 1 air")
    enemy = Proc("bk_enemy", ["moleman"], None)
    fleet = Proc("bk_fleet", ["wb1", "wb2", "wb3", "wb4"], None)
    try:
        if not enemy.joined() or not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        for n in fleet.names:
            kit(r, n)
        kit(r, "moleman", armor="iron", shield=False)
        r("tp wb1 0 -60 0", "tp wb2 2 -60 0", "tp wb3 0 -60 2", "tp wb4 2 -60 2", "tp moleman 40 -60 0", "time set day")
        fleet.say("!war")
        killed = fleet.wait(r"gg moleman|KILL moleman", 240)
        t = fleet.text()
        return killed, f"killed {killed}; modes {re.findall(r'\[war\] (\w+ -> \w+)', t)}; last hunt lines {re.findall(r'hunting moleman[^\n]*', t)[-2:]}"
    finally:
        fleet.stop()
        enemy.stop()


TESTS.update(runaway=runaway, skybase=skybase, skyraid=skyraid, bunker=bunker)


def strike4(r, tag, enemy_name, setup, enemy_at, armor="iron", shield=False, timeout=240, extra=None, day=True):
    """four kitted bots on the war against one enemy placed by setup(r) at enemy_at: did they kill him, and who of ours died."""
    flat_area(r, -40, -40, 90, 40)
    setup(r)
    enemy = Proc(tag + "_enemy", [enemy_name], None)
    fleet = Proc(tag + "_fleet", [f"{tag}{i}" for i in range(1, 5)], None)
    try:
        if not enemy.joined() or not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        for i, n in enumerate(fleet.names):
            kit(r, n)
            r(f"give {n} cobblestone 64", f"tp {n} {i % 2 * 2} -60 {i // 2 * 2}")
        kit(r, enemy_name, armor=armor, shield=shield)
        r(f"tp {enemy_name} {enemy_at}")
        if day:
            r("time set day")
        fleet.say("!war")
        if extra:
            extra(r, fleet)
        killed = fleet.wait(rf"gg {enemy_name}|KILL {enemy_name}", timeout)
        t = fleet.text()
        deaths = re.findall(r"DIED at \S+ \S+ \S+ \((\w+)\)", t)
        return killed and len(deaths) <= 1, f"killed {killed}; our deaths {deaths}; modes {re.findall(r'\[war\] (\w+ -> \w+)', t)}"
    finally:
        fleet.stop()
        enemy.stop()


def moat(r):
    """he stands on an island ringed by a lava moat four wide: bridge over it, nobody swims in lava."""
    def setup(r):
        r("fill 32 -61 -8 48 -61 8 lava", "fill 37 -61 -3 43 -61 3 grass_block")
    return strike4(r, "mo", "islander", setup, "40 -60 0")


def hole(r):
    """he camps in a 1x1 hole three deep: get him out of it (dig in beside, or down to him)."""
    def setup(r):
        r("fill 39 -64 -1 41 -61 1 stone", "fill 40 -63 0 40 -61 0 air")
    return strike4(r, "ho", "camper", setup, "40 -63 0")


def cliff(r):
    """he is on top of a stone cliff twelve high: climb it (pillar or stairs) and fight him on top."""
    def setup(r):
        r("fill 34 -60 -10 60 -49 10 stone")
    return strike4(r, "cl", "climber", setup, "45 -48 0")


def blink(r):
    """mid fight he is teleported 90 blocks off (an ender pearl run): they find him again and finish it."""
    def setup(r):
        pass
    def extra(r, fleet):
        if fleet.wait(r"FIGHT\] <cr\d> hit blinker", 120):
            r("tp blinker 120 -60 70")
    return strike4(r, "cr", "blinker", setup, "30 -60 0", extra=extra)


def night(r):
    """the strike happens at night with monsters about: kill him, and the mobs do not take our bots."""
    def setup(r):
        r("time set midnight", "difficulty normal", "gamerule spawn_monsters true")
        for x in (10, 20, 30):
            r(f"summon zombie {x} -60 8", f"summon skeleton {x} -60 -8")
    try:
        res = strike4(r, "nt", "nightowl", setup, "45 -60 0", day=False)
    finally:
        r("difficulty peaceful", "gamerule spawn_monsters false", "time set day")
    return res


TESTS.update(moat=moat, hole=hole, cliff=cliff, blink=blink, night=night)


def vault(r):
    """he sits sealed in obsidian (iron pickaxes cannot mine it): the bots see there is no way in, call the strike off,
    and go back to work instead of standing at the wall; nobody gets stuck or dies."""
    flat_area(r, -40, -40, 90, 40)
    r("fill 37 -61 -3 43 -56 3 obsidian", "fill 39 -60 -1 41 -58 1 air", "setblock 40 -57 0 glass")
    enemy = Proc("vt_enemy", ["vaulter"], None)
    fleet = Proc("vt_fleet", [f"vt{i}" for i in range(1, 5)], None)
    try:
        if not enemy.joined() or not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        for i, n in enumerate(fleet.names):
            kit(r, n)
            r(f"tp {n} {i % 2 * 2} -60 {i // 2 * 2}")
        kit(r, "vaulter", armor="iron", shield=False)
        r("tp vaulter 40 -60 0", "time set day")
        time.sleep(1)
        r("tp vt1 36 -60 -5")   # (one of ours walks past and sees him in there: his kit is known)
        fleet.say("!war")
        gave_up = fleet.wait(r"can't find a way to vaulter|no way to get to vaulter", 200)
        time.sleep(30)
        t = fleet.text()
        stuck = len(re.findall(r"i'm stuck", t))
        deaths = re.findall(r"DIED at \S+ \S+ \S+ \((\w+)\)", t)
        back = bool(re.search(r"Assault -> Build|Defend -> Build|the strike is off", t))
        return gave_up and back and not deaths, f"gave up {gave_up}; strike off {back}; stuck {stuck}; deaths {deaths}; modes {re.findall(r'\[war\] (\w+ -> \w+)', t)}"
    finally:
        fleet.stop()
        enemy.stop()


TESTS["vault"] = vault


def reinforce(r):
    """four kitted bots strike one player; mid fight two more in diamond arrive. the strike should be called off and
    the bots fall back: losing one is war, losing all four is a plan that does not look."""
    flat_area(r, -40, -40, 90, 40)
    enemy = Proc("rf_enemy", ["lonewolf", "helperA", "helperB"], None)
    fleet = Proc("rf_fleet", [f"rf{i}" for i in range(1, 5)], None)
    try:
        if not enemy.joined() or not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        for i, n in enumerate(fleet.names):
            kit(r, n)
            r(f"tp {n} {i % 2 * 2} -60 {i // 2 * 2}")
        kit(r, "lonewolf", armor="iron", shield=False)
        for n in ("helperA", "helperB"):
            kit(r, n, armor="diamond", sword="diamond_sword")
            r(f"tp {n} 300 -60 300")
        r("tp lonewolf 40 -60 0", "time set day")
        fleet.say("!war")
        enemy.say("!war")
        if not fleet.wait(r"FIGHT\] <rf\d> hit lonewolf", 120):
            return False, "the strike never started"
        r("tp helperA 44 -60 2", "tp helperB 44 -60 -2")
        off = fleet.wait(r"the strike is off|Assault -> Build|falling back", 60)
        time.sleep(40)
        t = fleet.text()
        deaths = re.findall(r"DIED at \S+ \S+ \S+ \((\w+)\)", t)
        return off and len(deaths) <= 2, f"called off {off}; our deaths {len(deaths)}; modes {re.findall(r'\[war\] (\w+ -> \w+)', t)}"
    finally:
        fleet.stop()
        enemy.stop()


def flee(r):
    """the target is nearly dead and runs for it: the bots chase him down and finish him."""
    def setup(r):
        pass
    def extra(r, fleet):
        if fleet.wait(r"FIGHT\] <fl\d> vs runner", 120):
            r("effect give runner speed 30 1 true", "effect give runner instant_damage 1 0 true")
            for _ in range(12):   # (running off at a sprint: ~5.6 blocks a second)
                r("execute as runner at @s run tp @s ~5 ~ ~1")
                time.sleep(1)
    return strike4(r, "fl", "runner", setup, "35 -60 0", extra=extra, timeout=200)


TESTS.update(reinforce=reinforce, flee=flee)

# ------------------------------------------------------------------------------------------------ 2026-11-12 fixes

def pressure(r):
    """the start of the game: three bots with stone swords, a player with nothing on and a wooden sword. nobody has loot
    yet, so the fleet should go in on him together (pressure), not wait for full iron that nobody has."""
    flat_area(r, -40, -40, 60, 40)
    enemy = Proc("pr_enemy", ["newbie"], None)
    fleet = Proc("pr_fleet", ["wp1", "wp2", "wp3"], None)
    try:
        if not enemy.joined() or not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        for n in fleet.names:
            kit(r, n, armor=None, sword="stone_sword", shield=False)
        kit(r, "newbie", armor=None, sword="wooden_sword", shield=False)
        r("tp wp1 0 -60 0", "tp wp2 2 -60 0", "tp wp3 0 -60 2", "tp newbie 28 -60 4", "time set day")
        fleet.say("!war")
        # (he stays put: a second bot on its own war runs off across the superflat looking for stone, and a chase at the
        # same speed never ends. he fights back when hit, like anyone)
        ok = fleet.wait(r"gg newbie|KILL newbie", 150)
        t = fleet.text()
        deaths = len(re.findall(r"<wp\d> died at", t))
        return ok, f"assault {'-> Assault' in t}; killed {ok}; our deaths {deaths}"
    finally:
        fleet.stop()
        enemy.stop()


def help_mate(r):
    """a player stronger than any one of us jumps the bot standing apart from the others: it calls, and the two close by
    come and fight with it (none of them would take him alone)."""
    flat_area(r, -40, -40, 60, 40)
    enemy = Proc("hm_enemy", ["bully"], None)
    fleet = Proc("hm_fleet", ["wh1", "wh2", "wh3"], None)
    try:
        if not enemy.joined() or not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        for n in fleet.names:
            kit(r, n, armor="iron", sword="iron_sword", shield=False)
        kit(r, "bully", armor="diamond", sword="diamond_sword", shield=True)
        r("tp wh1 0 -60 0", "tp wh2 14 -60 0", "tp wh3 14 -60 3", "tp bully -12 -60 0", "time set day")
        fleet.say("!war")
        time.sleep(6)
        enemy.say("!attack wh1")
        helped = fleet.wait(r"<wh[23]> .*(helping wh1|brawl bully)", 60)
        t = fleet.text()
        return helped, f"helped {helped}; fights {len(re.findall(r'brawl bully:', t))}; our deaths {len(re.findall(r'<wh\d> died at', t))}"
    finally:
        fleet.stop()
        enemy.stop()


def village(r):
    """a player spends a minute in a village house (bell, beds, chests, a smoker), then logs off: that is the world's
    house, not his base, and nobody raids it."""
    flat_area(r, -20, -20, 80, 40)
    vx, vz = 50, 0
    r(f"setblock {vx} {FLAT} {vz} bell[attachment=floor]",
      f"setblock {vx + 6} {FLAT} {vz} chest" + '{Items:[{Slot:0b,id:"minecraft:bread",count:3}]}',
      f"setblock {vx + 6} {FLAT} {vz + 3} smoker",
      f"setblock {vx + 8} {FLAT} {vz + 2} white_bed[part=foot,facing=east]", f"setblock {vx + 9} {FLAT} {vz + 2} white_bed[part=head,facing=east]",
      f"setblock {vx + 3} {FLAT} {vz + 6} crafting_table")
    enemy = Proc("vg_enemy", ["tourist"], None)
    fleet = Proc("vg_fleet", ["wv1", "wv2", "wv3"], None)
    try:
        if not enemy.joined() or not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        for n in fleet.names:
            kit(r, n, armor=None, sword="stone_sword", shield=False)
        r("tp wv1 0 -60 0", "tp wv2 2 -60 2", "tp wv3 -2 -60 2", f"tp tourist {vx + 7} -60 {vz + 1}", "time set day", "gamerule advance_time false")
        kit(r, "tourist", armor="iron")
        fleet.say("!war")
        t0 = time.time()
        while time.time() - t0 < 60:
            r(f"tp tourist {vx + 6 + int((time.time() - t0) % 3)} -60 {vz + 1 + int((time.time() - t0) % 2)}")
            time.sleep(5)
        enemy.stop()
        r("kick tourist")
        raided = fleet.wait(r"raiding|RAID ", 60)
        return not raided, f"raided the village {raided}"
    finally:
        fleet.stop()
        enemy.stop()


def hideout(r):
    """three kitted bots on the war, far from spawn, deep ground under them: one digs the fleet's hideout under the home
    (a lit room), the home moves into it, and the beds go down there."""
    x0, z0 = 150, -30
    r(f"forceload add {x0 - 40} {z0 - 40} {x0 + 70} {z0 + 70}")
    for x in range(x0 - 30, x0 + 30, 16):
        for z in range(z0 - 30, z0 + 30, 16):
            r(f"fill {x} -63 {z} {x + 15} -46 {z + 15} stone", f"fill {x} -45 {z} {x + 15} -45 {z + 15} grass_block",
              f"fill {x} -44 {z} {x + 15} -30 {z + 15} air")
    fleet = Proc("ho2_fleet", ["wk1", "wk2", "wk3"], None)
    try:
        if not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        for n in fleet.names:
            kit(r, n)
            r(f"give {n} torch 8", f"give {n} white_bed 1", f"give {n} coal 16")
        r(f"tp wk1 {x0} -44 {z0}", f"tp wk2 {x0 + 2} -44 {z0}", f"tp wk3 {x0} -44 {z0 + 2}", "time set day", "gamerule advance_time false")
        fleet.say("!war")
        home = fleet.wait(r"founded the fleet's home", 60)
        dug = fleet.wait(r"dug the fleet's hideout", 420)
        bed = fleet.wait(r"my bed is at home now", 180) if dug else False
        t = fleet.text()
        m = re.findall(r"dug the fleet's hideout at (-?\d+) (-?\d+) (-?\d+)", t)
        return dug, f"home {home}; hideout {m[-1] if m else None}; a bed down there {bed}; fails {re.findall(r'hideout could not be dug \(([^)]*)', t)}"
    finally:
        fleet.stop()


TESTS.update(pressure=pressure, help=help_mate, village=village, hideout=hideout)

if __name__ == "__main__":
    names = sys.argv[1:] or list(TESTS)
    srv = Server(fresh=True)
    srv.start()
    r = srv.rcon
    r("gamerule spawn_monsters false", "difficulty peaceful", "time set day", "gamerule keep_inventory false",
      "forceload add -64 -64 128 64")
    time.sleep(3)
    res = []
    try:
        for n in names:
            r("kill @e[type=!player]")
            t = time.time()
            try:
                ok, msg = TESTS[n](r)
            except Exception as e:
                ok, msg = False, f"crashed: {e!r}"
            res.append((n, ok))
            print(f"{'PASS' if ok else 'FAIL'} {n:10} {msg} ({time.time() - t:.0f}s)", flush=True)
            time.sleep(3)
    finally:
        srv.stop()
    print(sum(ok for _, ok in res), "/", len(res), "passed")
