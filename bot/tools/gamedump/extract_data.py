"""extracts the json game data the bot reasons with from the server jar.

writes into <out>:
  tags.json     block and item tags, fully resolved to plain names (no "minecraft:" prefix)
  recipes.json  crafting (shaped / shapeless) and furnace recipes, ingredients resolved to item name lists
  loot.json     expected drops of every block and entity, evaluated for a player without silk touch / shears /
                fortune / looting (what the bot actually gets)

usage: python -I extract_data.py <server.jar> <out dir> [decompiled src dir]
  world.json    dimension types (spawn light rules, bed rules) and each mob's spawn check (from the decompiled source)
"""
import json
import os
import re
import sys
import zipfile

NS = "minecraft:"


def strip(name):
    return name[len(NS):] if name.startswith(NS) else name


class Jar:
    def __init__(self, path):
        self.z = zipfile.ZipFile(path)
        self.names = self.z.namelist()

    def files(self, prefix):
        prefix = "data/minecraft/" + prefix
        for n in self.names:
            if n.startswith(prefix) and n.endswith(".json"):
                yield n[len(prefix):-5], json.loads(self.z.read(n))


# ---------------------------------------------------------------- tags

def load_tags(jar, kind):
    raw = {k: v for k, v in jar.files("tags/" + kind + "/")}
    resolved = {}

    def resolve(tag, stack=()):
        if tag in resolved:
            return resolved[tag]
        out = []
        for v in raw.get(tag, {}).get("values", []):
            if isinstance(v, dict):          # {"id": ..., "required": false}
                v = v["id"]
            if v.startswith("#"):
                t = strip(v[1:])
                if t not in stack:
                    out.extend(resolve(t, stack + (tag,)))
            else:
                out.append(strip(v))
        seen, res = set(), []
        for x in out:
            if x not in seen:
                seen.add(x)
                res.append(x)
        resolved[tag] = res
        return res

    for t in raw:
        resolve(t)
    return resolved


# ---------------------------------------------------------------- recipes

def ingredient(v, item_tags):
    """an ingredient is "item", "#tag" or a list of those -> list of item names."""
    if isinstance(v, list):
        out = []
        for x in v:
            out.extend(ingredient(x, item_tags))
        return out
    if isinstance(v, dict):                 # older {"item": ...} / {"tag": ...} forms
        if "tag" in v:
            return list(item_tags.get(strip(v["tag"]), []))
        return [strip(v["item"])]
    if v.startswith("#"):
        return list(item_tags.get(strip(v[1:]), []))
    return [strip(v)]


def load_recipes(jar, item_tags):
    out = []
    for name, r in jar.files("recipe/"):
        t = strip(r.get("type", ""))
        res = r.get("result")
        if isinstance(res, str):
            res = {"id": res}
        if t == "crafting_shaped":
            key = {k: ingredient(v, item_tags) for k, v in r["key"].items()}
            pattern = r["pattern"]
            grid = [[(key[c] if c != " " else None) for c in row] for row in pattern]
            out.append({"name": name, "type": "shaped", "result": strip(res["id"]), "count": res.get("count", 1),
                        "width": max(len(row) for row in pattern), "height": len(pattern), "grid": grid})
        elif t == "crafting_shapeless":
            ings = [ingredient(v, item_tags) for v in r["ingredients"]]
            out.append({"name": name, "type": "shapeless", "result": strip(res["id"]), "count": res.get("count", 1),
                        "ingredients": ings})
        elif t in ("smelting", "blasting", "smoking", "campfire_cooking"):
            out.append({"name": name, "type": t, "result": strip(res["id"]), "count": res.get("count", 1),
                        "input": ingredient(r["ingredient"], item_tags), "time": r.get("cookingtime", 200),
                        "xp": r.get("experience", 0)})
    out.sort(key=lambda x: x["name"])
    return out


# ---------------------------------------------------------------- loot

class Ctx:
    """evaluation context: a survival player with plain tools, killing the mob themselves."""
    silk = False
    shears = False


def cond_prob(c):
    """probability that a loot condition passes for the bot (deterministic ones are 0 or 1)."""
    if isinstance(c, str):                   # reference to a predicate file, e.g. minecraft:tool/can_silk_touch
        n = strip(c)
        if "silk" in n:
            return 1.0 if Ctx.silk else 0.0
        if "shear" in n:
            return 1.0 if Ctx.shears else 0.0
        return 0.0
    t = strip(c.get("type", c.get("condition", "")))
    if t in ("survives_explosion", "killed_by_player", "block_state_property"):
        return 1.0
    if t == "random_chance":
        ch = c.get("chance", 1.0)
        return ch if isinstance(ch, (int, float)) else 0.5
    if t == "random_chance_with_enchanted_bonus":
        ch = c.get("unenchanted_chance", 0.0)
        return ch if isinstance(ch, (int, float)) else 0.0
    if t == "table_bonus":
        return c["chances"][0]
    if t == "inverted":
        return 1.0 - cond_prob(c["term"])
    if t == "any_of":
        p = 0.0
        for x in c["terms"]:
            p = p + cond_prob(x) * (1 - p)
        return p
    if t == "all_of":
        p = 1.0
        for x in c["terms"]:
            p *= cond_prob(x)
        return p
    if t == "match_tool":
        pred = json.dumps(c.get("predicate", {}))
        if "shears" in pred:
            return 1.0 if Ctx.shears else 0.0
        if "silk" in pred:
            return 1.0 if Ctx.silk else 0.0
        return 0.0
    return 0.0                               # entity_properties (on fire, baby...), weather, location, ...


def conds(obj):
    p = 1.0
    for c in obj.get("conditions", []):
        p *= cond_prob(c)
    if "condition" in obj and isinstance(obj["condition"], (str, dict)) and obj.get("type") != "minecraft:inverted":
        p *= cond_prob(obj["condition"])
    return p


def number(v):
    if isinstance(v, (int, float)):
        return float(v)
    t = strip(v.get("type", "uniform"))
    if t == "uniform":
        return (number(v["min"]) + number(v["max"])) / 2.0
    if t == "constant":
        return float(v["value"])
    if t == "binomial":
        return number(v["n"]) * number(v["p"])
    return 1.0


def entry_drops(e):
    """expected drops of one loot entry -> dict item -> expected count (already weighted by its own conditions)."""
    t = strip(e.get("type", ""))
    p = conds(e)
    if p <= 0:
        return {}
    if t == "item":
        count = 1.0
        mods = e.get("functions", e.get("modifier", []))
        if isinstance(mods, dict):
            mods = [mods]
        for m in mods:
            if not isinstance(m, dict):
                continue
            if strip(m.get("function", m.get("type", ""))) == "set_count" and cond_prob_all(m):
                if m.get("add"):
                    count += number(m["count"])
                else:
                    count = number(m["count"])
        return {strip(e["name"]): max(0.0, count) * p}
    if t == "alternatives":
        out, remaining = {}, 1.0
        for ch in e["children"]:
            pc = conds(ch)
            if pc <= 0:
                continue
            sub = entry_drops({**ch, "conditions": [], "condition": None})
            for k, v in sub.items():
                out[k] = out.get(k, 0.0) + v * pc * remaining
            remaining *= (1 - pc)
            if remaining <= 1e-9:
                break
        return {k: v * p for k, v in out.items()}
    if t in ("group", "sequence"):
        out = {}
        for ch in e["children"]:
            for k, v in entry_drops(ch).items():
                out[k] = out.get(k, 0.0) + v
        return {k: v * p for k, v in out.items()}
    return {}                                # empty, loot_table, tag, dynamic


def cond_prob_all(m):
    p = 1.0
    for c in m.get("conditions", []):
        p *= cond_prob(c)
    if isinstance(m.get("condition"), (str, dict)):
        p *= cond_prob(m["condition"])
    return p > 0.5


def table_drops(table):
    out = {}
    for pool in table.get("pools", []):
        pp = conds(pool)
        if pp <= 0:
            continue
        rolls = number(pool.get("rolls", 1))
        entries = pool.get("entries", [])
        total_w = sum(e.get("weight", 1) for e in entries) or 1
        single = len(entries) == 1
        for e in entries:
            w = 1.0 if single else e.get("weight", 1) / total_w
            for k, v in entry_drops(e).items():
                out[k] = out.get(k, 0.0) + v * w * rolls * pp
    return {k: round(v, 4) for k, v in out.items() if v > 1e-4}


def load_loot(jar):
    blocks, entities = {}, {}
    for name, t in jar.files("loot_table/blocks/"):
        blocks[name] = table_drops(t)
    for name, t in jar.files("loot_table/entities/"):
        if "/" in name:                      # sheep/white etc. handled by the main sheep table
            continue
        entities[name] = table_drops(t)
    # sheep drop wool of their colour; the main table references sub tables we skip, so add white wool by hand
    for color_table in ("sheep/white",):
        pass
    if "sheep" in entities and not any("wool" in k for k in entities["sheep"]):
        entities["sheep"]["white_wool"] = 1.0
    # what a chest found out in the world holds on average: the world does not say which structure a chest belongs
    # to, so every generated chest table counts the same (villages, ruins, dungeons, mineshafts, temples...)
    chests = [table_drops(t) for name, t in jar.files("loot_table/chests/")]
    avg = {}
    for d in chests:
        for k, v in d.items():
            avg[k] = avg.get(k, 0.0) + v / max(1, len(chests))
    return {"blocks": blocks, "entities": entities, "chests": {k: round(v, 3) for k, v in avg.items() if v >= 0.01}}


# ---------------------------------------------------------------- dimensions and spawning

def load_dimensions(jar):
    """the vanilla dimension types: height, light, monster spawn light rules, bed rules, water evaporating."""
    dims = {}
    for name, d in jar.files("dimension_type/"):
        attrs = d.get("attributes", {})
        light = d.get("monster_spawn_light_level", 0)
        if isinstance(light, dict):
            light = {"min": light.get("min_inclusive", 0), "max": light.get("max_inclusive", 0)}
        else:
            light = {"min": light, "max": light}
        bed = attrs.get("minecraft:gameplay/bed_rule", {})
        dims[name] = {
            "min_y": d.get("min_y", 0), "height": d.get("height", 256), "has_skylight": d.get("has_skylight", False),
            "has_ceiling": d.get("has_ceiling", False), "ambient_light": d.get("ambient_light", 0.0),
            "monster_block_light_limit": d.get("monster_spawn_block_light_limit", 0),
            "monster_light": light,
            "bed_sets_spawn": bed.get("can_set_spawn", "never") != "never",
            "bed_sleep": bed.get("can_sleep", "never"),
            "bed_explodes": bool(bed.get("explodes", False)) or bool(bed.get("destroy_on_use", False)),
            "respawn_anchor_works": attrs.get("minecraft:gameplay/respawn_anchor_works", False),
            "water_evaporates": attrs.get("minecraft:gameplay/water_evaporates", False),
        }
    return dims


SPAWN_RULE = re.compile(r"register\(\s*EntityTypes\.(\w+),\s*SpawnPlacementTypes\.\w+,\s*Heightmap\.Types\.\w+,\s*(\w+)::(\w+)\s*\)", re.S)


def load_spawn_rules(src):
    """which spawn check each mob uses (SpawnPlacements in the decompiled server source): checkMonsterSpawnRules
    means it needs the dark, checkAnyLightMonsterSpawnRules spawns at any light, and so on."""
    path = os.path.join(src, "server/net/minecraft/world/entity/SpawnPlacements.java")
    if not os.path.exists(path):
        print("no decompiled source at", path, "- spawn rules left out")
        return {}
    text = open(path, encoding="utf-8").read()
    return {m.group(1).lower(): m.group(3) for m in SPAWN_RULE.finditer(text)}


def load_fuel(jar, game_json):
    """furnace burn ticks per item: game.json has a constant (burnTicks) or a reference to a context_int_provider in
    the jar (burnRef), evaluated here for a normal furnace (the not fast-cooking branch)."""
    providers = dict(jar.files("context_int_provider/"))

    def ev(v):
        if isinstance(v, (int, float)):
            return v
        if isinstance(v, str):
            return ev(providers[strip(v)])
        t = strip(v.get("type", ""))
        if t == "div":
            return ev(v["left"]) / max(1, ev(v["right"]))
        if t == "mul":
            return ev(v["left"]) * ev(v["right"])
        if t == "conditional":
            return ev(v["on_false"])
        if t == "constant":
            return ev(v["value"])
        raise ValueError("unknown int provider " + t)

    ref = re.compile(r"context_int_provider / minecraft:([\w/]+)")
    fuel = {}
    with open(game_json) as f:
        for item in json.load(f)["items"]:
            if "burnTicks" in item:
                fuel[item["name"]] = item["burnTicks"]
            elif "burnRef" in item and (m := ref.search(item["burnRef"])):
                try:
                    fuel[item["name"]] = int(ev(m.group(1)))
                except (KeyError, ValueError) as e:
                    print("fuel of", item["name"], "not evaluated:", e)
    return fuel


def main():
    jar = Jar(sys.argv[1])
    out = sys.argv[2]
    src = sys.argv[3] if len(sys.argv) > 3 else os.path.join(out, "../../work/mc26.3/src")
    with open(out + "/world.json", "w") as f:
        json.dump({"dimensions": load_dimensions(jar), "spawn_rules": load_spawn_rules(src),
                   "fuel": load_fuel(jar, out + "/game.json")}, f, indent=1)
    block_tags = load_tags(jar, "block")
    item_tags = load_tags(jar, "item")
    entity_tags = load_tags(jar, "entity_type")
    with open(out + "/tags.json", "w") as f:
        json.dump({"block": block_tags, "item": item_tags, "entity_type": entity_tags}, f)
    recipes = load_recipes(jar, item_tags)
    with open(out + "/recipes.json", "w") as f:
        json.dump(recipes, f)
    loot = load_loot(jar)
    with open(out + "/loot.json", "w") as f:
        json.dump(loot, f, indent=0)
    print(f"tags: {len(block_tags)} block, {len(item_tags)} item; recipes: {len(recipes)}; "
          f"loot: {len(loot['blocks'])} blocks, {len(loot['entities'])} entities, {len(loot['chests'])} chest items")


if __name__ == "__main__":
    main()
