"""extracts the minecraft textures the dashboard draws with into bot/web/mc/ (local use only).

from the client jar: every block's face textures (blockstates -> models -> parents -> texture variables), every
item's icon (items/*.json -> model -> layer0, or the block it places), the colormaps. from the decompiled client
source: which blocks are tinted and how (BlockColors.createDefault). from the server jar: the plains biome's
temperature, downfall and water colour (the tint the page uses everywhere, it has no biome data).

writes:
  web/mc/block/*.png, web/mc/item/*.png, web/mc/colormap/*.png   the textures used
  web/mc/blocks.json   {block: {"up": [layer...], "down": [...], "side": [...], "see": bool}}
                        a layer is [texture, tint] with tint null / "grass" / "foliage" / "dry_foliage" / "water" / 0xRRGGBB
  web/mc/items.json    {item: {"tex": "item/x"} | {"block": "x"}}
  web/mc/tints.json    {"temperature", "downfall", "water": 0xRRGGBB}

usage: python -I extract_textures.py <client.jar> <server.jar> <decompiled src dir> <bot/web>
"""
import json
import os
import re
import sys
import zipfile

NS = "minecraft:"


def strip(n):
    return n[len(NS):] if n.startswith(NS) else n


class Assets:
    def __init__(self, path):
        self.z = zipfile.ZipFile(path)
        self.names = set(self.z.namelist())
        self._models = {}

    def json(self, rel):
        p = "assets/minecraft/" + rel
        return json.loads(self.z.read(p)) if p in self.names else None

    def has_texture(self, tex):
        return f"assets/minecraft/textures/{tex}.png" in self.names

    def model(self, ref):
        """a model with its parents merged: textures (child wins) and the first elements found."""
        ref = strip(ref)
        if ref in self._models:
            return self._models[ref]
        m = self.json(f"models/{ref}.json") or {}
        textures, elements = {}, None
        if "parent" in m and not strip(m["parent"]).startswith("builtin/"):
            p = self.model(m["parent"])
            textures.update(p["textures"])
            elements = p["elements"]
        textures.update(m.get("textures", {}))
        if "elements" in m:
            elements = m["elements"]
        r = {"textures": textures, "elements": elements}
        self._models[ref] = r
        return r


def resolve(textures, ref, depth=0):
    """#side -> block/oak_log through the texture variables (a value may be {"sprite": ...})."""
    if isinstance(ref, dict):
        ref = ref.get("sprite")
    while isinstance(ref, str) and ref.startswith("#") and depth < 10:
        ref = textures.get(ref[1:])
        if isinstance(ref, dict):
            ref = ref.get("sprite")
        depth += 1
    if not isinstance(ref, str):
        return None
    return strip(ref) if ref and not ref.startswith("#") else None


def first_model(state):
    """the model of a blockstate's first variant (or first multipart piece)."""
    if "variants" in state:
        v = next(iter(state["variants"].values()))
        return (v[0] if isinstance(v, list) else v)["model"]
    if "multipart" in state:
        a = state["multipart"][0]["apply"]
        return (a[0] if isinstance(a, list) else a)["model"]
    return None


def faces_of(assets, model_ref, tints):
    m = assets.model(model_ref)
    tex, els = m["textures"], m["elements"]
    out = {}
    if els:
        # the layers of each face: every element that covers the whole face of the block (the grass side's tinted
        # overlay is a second full cube), else the biggest element's faces
        full = [e for e in els if e.get("from") == [0, 0, 0] and e.get("to") == [16, 16, 16]]
        use = full or [max(els, key=lambda e: (e["to"][0] - e["from"][0]) * (e["to"][1] - e["from"][1]) * (e["to"][2] - e["from"][2]))]
        for face, key in (("up", "up"), ("down", "down"), ("north", "side"), ("south", "side_s"), ("east", "side_e"), ("west", "side_w")):
            layers = []
            for e in use:
                f = e.get("faces", {}).get(face)
                if not f:
                    continue
                t = resolve(tex, f.get("texture"))
                if t and assets.has_texture(t):
                    ti = f.get("tintindex")
                    tint = tints[ti] if ti is not None and ti < len(tints) else None
                    layers.append([t, tint])
            if layers:
                out[key] = layers
    else:
        # no elements (cross plants, or special renders): the particle / first texture as all faces
        t = resolve(tex, "#particle") or resolve(tex, "#all") or resolve(tex, "#texture")
        if t and assets.has_texture(t):
            tint = tints[0] if tints else None
            for key in ("up", "down", "side"):
                out[key] = [[t, tint]]
    side = out.get("side") or out.get("side_s") or out.get("side_e") or out.get("side_w")
    if side:
        out["side"] = side
    for k in ("side_s", "side_e", "side_w"):
        out.pop(k, None)
    if "up" in out and "down" not in out:
        out["down"] = out["up"]
    if "side" in out:
        out.setdefault("up", out["side"])
        out.setdefault("down", out["side"])
    return out


TINT_SOURCE = {"grass": "grass", "grassBlock": "grass", "doubleTallGrass": "grass", "foliage": "foliage",
               "dryFoliage": "dry_foliage", "water": "water", "waterParticles": "water", "sugarCane": "grass"}


def load_tints(src):
    """BlockColors.createDefault: block -> [tint per tintindex]."""
    path = os.path.join(src, "client/net/minecraft/client/color/block/BlockColors.java")
    text = open(path, encoding="utf-8").read()
    body = text[text.index("createDefault"):text.index("return colors;")]
    out = {}
    for m in re.finditer(r"colors\.register\(\s*List\.of\((.*?)\),\s*((?:Blocks\.\w+\s*,?\s*)+)\);", body, re.S):
        layers = []
        for src_m in re.finditer(r"(BLANK_LAYER|BlockTintSources\.(\w+)\(([^)]*)\))", m.group(1)):
            if src_m.group(1) == "BLANK_LAYER":
                layers.append(None)
            elif src_m.group(2) == "constant":
                n = int(src_m.group(3).split(",")[0]) & 0xFFFFFF
                layers.append(n)
            else:
                layers.append(TINT_SOURCE.get(src_m.group(2)))
        for b in re.findall(r"Blocks\.(\w+)", m.group(2)):
            out[b.lower()] = layers
    return out


def display_of(assets, ref):
    """display.firstperson_righthand of a model, from the nearest model up the parent chain that has it."""
    r = strip(ref)
    for _ in range(12):
        j = assets.json(f"models/{r}.json")
        if not j:
            return None
        d = j.get("display", {}).get("firstperson_righthand")
        if d:
            return d
        if "parent" not in j:
            return None
        r = strip(j["parent"])
    return None


def item_texture(assets, model):
    """an item model definition (items/*.json "model") -> {"tex"} or {"block"}."""
    t = model.get("type", "")
    t = strip(t)
    if t == "model":
        ref = strip(model["model"])
        if ref.startswith("block/"):
            return {"block": ref[len("block/"):], "fp": display_of(assets, ref)}
        m = assets.model(ref)
        layer = resolve(m["textures"], "#layer0")
        if layer and assets.has_texture(layer):
            return {"tex": layer, "fp": display_of(assets, ref)}
        # an item model that is really a block model (parent block/...)
        up = resolve(m["textures"], "#up") or resolve(m["textures"], "#all") or resolve(m["textures"], "#particle")
        return {"tex": up} if up and assets.has_texture(up) else None
    if t == "special":
        base = strip(model.get("base", ""))
        m = assets.model(base) if base else None
        p = resolve(m["textures"], "#particle") if m else None
        return {"tex": p} if p and assets.has_texture(p) else None
    for key in ("fallback", "on_false", "model"):
        if isinstance(model.get(key), dict):
            r = item_texture(assets, model[key])
            if r:
                return r
    for key in ("cases", "entries"):
        for c in model.get(key, []):
            r = item_texture(assets, c["model"])
            if r:
                return r
    return None


def main():
    client, server, src, web = sys.argv[1:5]
    assets = Assets(client)
    out_dir = os.path.join(web, "mc")
    tints = load_tints(src)
    used = set()

    blocks = {}
    for n in sorted(assets.names):
        mm = re.fullmatch(r"assets/minecraft/blockstates/(\w+)\.json", n)
        if not mm:
            continue
        name = mm.group(1)
        ref = first_model(json.loads(assets.z.read(n)))
        if not ref:
            continue
        faces = faces_of(assets, ref, tints.get(name, []))
        if not faces:
            continue
        blocks[name] = faces
        for layers in faces.values():
            for t, _ in layers:
                used.add(t)

    items = {}
    for n in sorted(assets.names):
        mm = re.fullmatch(r"assets/minecraft/items/(\w+)\.json", n)
        if not mm:
            continue
        r = item_texture(assets, json.loads(assets.z.read(n))["model"])
        if r:
            items[mm.group(1)] = r
            if "tex" in r:
                used.add(r["tex"])

    for cm in ("grass", "foliage", "dry_foliage"):
        used.add("colormap/" + cm)
    # the HUD (hearts, food, armor, air), the empty equipment slot outlines and the potion effect icons
    hud = ["heart/full", "heart/half", "heart/container", "food_full", "food_half", "food_empty", "armor_full",
           "armor_half", "armor_empty", "air", "air_empty", "crosshair", "hotbar", "hotbar_selection",
           "experience_bar_background", "experience_bar_progress"]
    used.update("gui/sprites/hud/" + h for h in hud)
    for n in assets.names:
        mm = re.fullmatch(r"assets/minecraft/textures/((?:mob_effect|gui/sprites/container/slot)/\w+)\.png", n)
        if mm:
            used.add(mm.group(1))

    for t in used:
        data = assets.z.read(f"assets/minecraft/textures/{t}.png")
        p = os.path.join(out_dir, t + ".png")
        os.makedirs(os.path.dirname(p), exist_ok=True)
        with open(p, "wb") as f:
            f.write(data)

    plains = json.loads(zipfile.ZipFile(server).read("data/minecraft/worldgen/biome/plains.json"))
    water = int(plains["effects"]["water_color"].lstrip("#"), 16)
    sky = int(plains.get("attributes", {}).get("minecraft:visual/sky_color", "#78a7ff").lstrip("#"), 16)
    ow = json.loads(zipfile.ZipFile(server).read("data/minecraft/dimension_type/overworld.json"))
    fog = int(ow.get("attributes", {}).get("minecraft:visual/fog_color", "#c0d8ff").lstrip("#"), 16)
    with open(os.path.join(out_dir, "blocks.json"), "w") as f:
        json.dump(blocks, f, separators=(",", ":"))
    with open(os.path.join(out_dir, "items.json"), "w") as f:
        json.dump(items, f, separators=(",", ":"))
    with open(os.path.join(out_dir, "tints.json"), "w") as f:
        json.dump({"temperature": plains["temperature"], "downfall": plains["downfall"], "water": water, "sky": sky, "fog": fog}, f)
    print(f"{len(blocks)} blocks, {len(items)} items, {len(used)} textures -> {out_dir}")


if __name__ == "__main__":
    main()
