"""
food scenarios for the war fleet (the 2026-11-12 evening: the fleet ate every animal round home, then starved).
same harness as wartests.py (superflat server on 25590, its own fleet process per test).

run:  cd bot && dotnet build -c Release && python -I tools/scenarios/foodtests.py [name ...]
      (set TOBENATE_EXE to another tobenate.exe to test that build)
"""
import os, re, sys, time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import harness
from harness import Server
from wartests import Proc, kit, flat_area


def count(r, selector):
    out = r(f"execute if entity {selector}")
    m = re.search(r"Count: (\d+)", out)
    return int(m.group(1)) if m else 0


def food_items(r, name):
    inv = r(f"data get entity {name} Inventory")
    return re.findall(r'id: "minecraft:([a-z_]+)"', inv)


def starve(r, name):
    """empty food bar (hunger effect for a few seconds; the test runs on normal so it stays down)."""
    r(f"effect give {name} hunger 6 255 true")


def breed(r):
    """a kitted bot at home with seeds and wheat, two chickens and two cows by it: it feeds the pairs, young ones come."""
    flat_area(r, -30, -30, 30, 30)
    fleet = Proc("fb_fleet", ["wbr1"], None)
    try:
        if not fleet.joined():
            return False, "bot did not join"
        time.sleep(3)
        kit(r, "wbr1", food=40)
        r("give wbr1 wheat_seeds 16", "give wbr1 wheat 8", "tp wbr1 0 -60 0", "time set day", "gamerule advance_time false")
        for x, z in ((4, 4), (5, 3)):
            r(f"summon chicken {x} -60 {z}")
        for x, z in ((-4, 4), (-5, 3)):
            r(f"summon cow {x} -60 {z}")
        fleet.say("!war")
        fleet.wait(r"\[herd\] fed a \w+ \w+ \(4", 240)
        time.sleep(25)   # (a fed pair walks together and breeds within seconds; cows are slow)
        chickens, cows = count(r, "@e[type=chicken]"), count(r, "@e[type=cow]")
        fed = re.findall(r"\[herd\] fed a (\w+)", fleet.text())
        return chickens >= 3 and cows >= 3, f"chickens {chickens}, cows {cows} (were 2 + 2); fed {fed}"
    finally:
        fleet.stop()


def lead(r):
    """home has no cows; two graze 55 blocks out. a bot with wheat walks them home."""
    flat_area(r, -30, -30, 90, 30)
    fleet = Proc("fl_fleet", ["wld1"], None)
    try:
        if not fleet.joined():
            return False, "bot did not join"
        time.sleep(3)
        kit(r, "wld1", food=40)
        r("give wld1 wheat 6", "tp wld1 0 -60 0", "time set day", "gamerule advance_time false")
        r("summon cow 52 -60 0", "summon cow 53 -60 2")
        time.sleep(2)
        fleet.say("!war")
        got = fleet.wait(r"\[herd\] brought a cow home", 240)
        home = count(r, "@e[type=cow,x=0,y=-60,z=0,distance=..20]")
        return got and home >= 1, f"brought home {got}; cows within 20 of home {home}"
    finally:
        fleet.stop()


def noway(r):
    """two hungry bots. chickens in a bedrock pit nobody can get into (no building for animals); cows in the open the
    other way. the pit costs one bot one try, the other bot does not try at all, both eat."""
    flat_area(r, -40, -30, 40, 30)
    # the pit: bedrock walls 4 high round a 3x3 floor, chickens inside (visible, never reachable)
    r("fill -24 -61 -2 -20 -57 2 bedrock", "fill -23 -61 -1 -21 -57 1 air", "fill -23 -62 -1 -21 -62 1 bedrock")
    fleet = Proc("fn_fleet", ["wnw1", "wnw2"], None)
    try:
        if not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        r("difficulty normal")
        for n in fleet.names:
            kit(r, n, food=0)
            r(f"clear {n} cooked_beef")
        r("tp wnw1 0 -60 0", "tp wnw2 1 -60 1", "time set day", "gamerule advance_time false")
        for i in range(3):
            r(f"summon chicken -22 -61 {i - 1}")
        r("summon cow 26 -60 0", "summon cow 27 -60 3", "summon cow 25 -60 -3", "summon cow 28 -60 1")
        starve(r, "wnw1"), starve(r, "wnw2")
        time.sleep(7)
        fleet.say("!war")
        end = time.time() + 150
        while time.time() < end:
            if all(any(f in ("beef", "cooked_beef") for f in food_items(r, n)) for n in fleet.names):
                break
            time.sleep(2)
        t = fleet.text()
        tries = len(re.findall(r"cannot reach chicken", t))
        fed = [n for n in fleet.names if any(f in ("beef", "cooked_beef") for f in food_items(r, n))]
        return len(fed) == 2 and tries <= 3, f"fed {fed}; tries on the pit {tries}"
    finally:
        r("difficulty peaceful")
        fleet.stop()


def crops(r):
    """a hungry bot, no animals anywhere, a village-like field of ripe carrots and wheat by it: it harvests, replants, eats."""
    flat_area(r, -30, -30, 30, 30)
    r("fill 8 -61 -3 14 -61 3 farmland", "setblock 11 -61 0 water")
    r("fill 8 -60 -3 10 -60 3 carrots[age=7]", "fill 12 -60 -3 14 -60 3 wheat[age=7]", "setblock 11 -60 0 air")
    fleet = Proc("fc_fleet", ["wcr1"], None)
    try:
        if not fleet.joined():
            return False, "bot did not join"
        time.sleep(3)
        r("difficulty normal")
        kit(r, "wcr1", food=0)
        r("clear wcr1 cooked_beef", "tp wcr1 0 -60 0", "time set day", "gamerule advance_time false")
        starve(r, "wcr1")
        time.sleep(7)
        fleet.say("!war")
        def no_animals():   # (the superflat spawns its own: the bot rightly hunts those first)
            for a in ("cow", "pig", "sheep", "chicken", "rabbit"):
                r(f"kill @e[type={a}]")
        no_animals()
        end = time.time() + 150
        while time.time() < end:
            no_animals()
            inv = food_items(r, "wcr1")
            if "carrot" in inv and ("bread" in inv or "wheat" in inv):
                break
            time.sleep(2)
        inv = food_items(r, "wcr1")
        replanted = sum(1 for x in range(8, 15) for z in range(-3, 4) if "passed" in r(f"execute if block {x} -60 {z} #minecraft:crops"))
        food = r("data get entity wcr1 foodLevel")
        return "carrot" in inv or "bread" in inv, f"bag {sorted(set(inv))}; crops standing again {replanted}/41; {food.split(':')[-1].strip()}"
    finally:
        r("difficulty peaceful")
        fleet.stop()


def lootloop(r):
    """a starving bot on a food run when a teammate dies beside it: it keeps going for food (the pile waits), no loop."""
    flat_area(r, -30, -30, 30, 30)
    fleet = Proc("fo_fleet", ["wll1", "wll2"], None)
    try:
        if not fleet.joined():
            return False, "bots did not join"
        time.sleep(3)
        r("difficulty normal")
        kit(r, "wll1", food=0)
        kit(r, "wll2", food=0)
        r("clear wll1 cooked_beef", "clear wll2 cooked_beef", "tp wll1 0 -60 0", "tp wll2 3 -60 0", "time set day", "gamerule advance_time false")
        r("summon cow 25 -60 10", "summon cow 26 -60 12", "summon cow 24 -60 8")
        starve(r, "wll1")
        time.sleep(7)
        fleet.say("!war")
        fleet.wait(r"wll1.*(getting food|too hungry)", 30)
        time.sleep(2)
        r("kill wll2")
        time.sleep(25)
        t = fleet.text()
        loops = len(re.findall(r"<wll1> \[ai\] too hungry to keep up", t))
        inv = food_items(r, "wll1")
        ate = any(f in ("beef", "cooked_beef") for f in inv) or "<wll1> [ai] eating" in t
        return loops <= 3 and ate, f"'too hungry' said {loops} times; got beef {ate}"
    finally:
        r("difficulty peaceful")
        fleet.stop()


TESTS = {"breed": breed, "lead": lead, "noway": noway, "crops": crops, "lootloop": lootloop}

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
