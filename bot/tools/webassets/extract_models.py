"""extracts what the dashboard's 3D view needs to draw blocks and mobs like the game (local use only).

from the client jar:
  web/mc/blockstates.json  {block: {"variants": {...}} | {"multipart": [...]}, plus "tints": [per tintindex]}
  web/mc/models.json       {model: {"ao": bool, "elements": [...]}}: parents merged, texture variables resolved to
                            texture paths (so the page never walks a parent chain)
  web/mc/entity_textures.json  {entity type: texture} for the models in entities.json (made by EntityModels.java)
  the textures all of them use, the block breaking stages, the default player skin (the bot's arm)

usage: python -I extract_models.py <client.jar> <decompiled src dir> <bot/web>
"""
import json
import os
import re
import sys
import zipfile

sys.path.insert(0, os.path.dirname(__file__))
from extract_textures import Assets, strip, load_tints  # noqa: E402


def flatten(assets, ref):
    """a model with its parent chain merged and every face's texture resolved to a texture path."""
    m = assets.model(ref)
    raw = assets.json(f"models/{strip(ref)}.json") or {}
    ao = True
    r = strip(ref)
    while True:   # ambientocclusion: the nearest model that says
        j = assets.json(f"models/{r}.json") or {}
        if "ambientocclusion" in j:
            ao = j["ambientocclusion"]
            break
        if "parent" not in j:
            break
        r = strip(j["parent"])
    tex = m["textures"]

    def res(t):
        if isinstance(t, dict):
            t = t.get("sprite")
        depth = 0
        while isinstance(t, str) and t.startswith("#") and depth < 10:
            t = tex.get(t[1:])
            if isinstance(t, dict):
                t = t.get("sprite")
            depth += 1
        return strip(t) if isinstance(t, str) and not t.startswith("#") else None

    elements = []
    for e in m["elements"] or []:
        faces = {}
        for d, f in e.get("faces", {}).items():
            t = res(f.get("texture"))
            if not t or not assets.has_texture(t):
                continue
            face = {"t": t}
            for k in ("uv", "cullface", "rotation", "tintindex"):
                if k in f:
                    face[k] = f[k]
            faces[d] = face
        if faces:
            el = {"from": e["from"], "to": e["to"], "faces": faces}
            if "rotation" in e:
                el["rotation"] = e["rotation"]
            if e.get("shade") is False:
                el["shade"] = False
            elements.append(el)
    return {"ao": ao, "elements": elements}


def models_in(state):
    def apply_models(a):
        for x in (a if isinstance(a, list) else [a]):
            yield x["model"]
    if "variants" in state:
        for v in state["variants"].values():
            yield from apply_models(v)
    for part in state.get("multipart", []):
        yield from apply_models(part["apply"])


def main():
    client, src, web = sys.argv[1:4]
    assets = Assets(client)
    out = os.path.join(web, "mc")
    tints = load_tints(src)
    used = set()

    states, models = {}, {}
    for n in sorted(assets.names):
        mm = re.fullmatch(r"assets/minecraft/blockstates/(\w+)\.json", n)
        if not mm:
            continue
        name = mm.group(1)
        st = json.loads(assets.z.read(n))
        if name in tints:
            st["tints"] = tints[name]
        states[name] = st
        for ref in models_in(st):
            key = strip(ref)
            if key not in models:
                models[key] = flatten(assets, ref)
                for e in models[key]["elements"]:
                    for f in e["faces"].values():
                        used.add(f["t"])

    # the entity models' textures: the type's own picture (entity/<type>/<type>.png, else its temperate variant, else
    # the first one in its folder that is not a baby or an overlay)
    with open(os.path.join(out, "entities.json")) as f:
        layers = json.load(f)
    entity_files = sorted(n for n in assets.names if n.startswith("assets/minecraft/textures/entity/") and n.endswith(".png"))
    rel = [n[len("assets/minecraft/textures/"):-4] for n in entity_files]
    ent_tex = {}
    for key in layers:
        model, layer = key.split(":")
        if layer != "main" or "/" in model:
            continue
        base = model.replace("_baby", "")

        def rank(r):
            folder, _, file = r.rpartition("/")
            if r.endswith(f"/{base}/{base}") or r == f"entity/{base}":
                return 0
            if folder.endswith("/" + base) and file in (f"{base}_temperate", f"temperate_{base}"):
                return 1
            if folder.endswith("/" + base) and "baby" not in file and not re.search(r"(overlay|eyes|armor|saddle|collar|_e$|angry|tame)", file):
                return 2 + len(file) / 100
            if file in (base, f"{base}_temperate"):
                return 3
            return None
        ranked = sorted((rank(r), r) for r in rel if rank(r) is not None)
        cands = [ranked[0][1]] if ranked else []
        if model == "chest":
            cands = ["entity/chest/normal"]
        if model == "ender_dragon":
            cands = ["entity/enderdragon/dragon"]
        if model in ("player", "player_slim"):
            cands = ["entity/player/wide/steve"]
        if cands:
            t = sorted(cands, key=len)[0]
            ent_tex[model] = t
            used.add(t)

    used.update(f"block/destroy_stage_{i}" for i in range(10))
    used.add("entity/player/wide/steve")
    for t in used:
        p = os.path.join(out, t + ".png")
        if os.path.exists(p):
            continue
        name = f"assets/minecraft/textures/{t}.png"
        if name not in assets.names:
            continue
        os.makedirs(os.path.dirname(p), exist_ok=True)
        with open(p, "wb") as f:
            f.write(assets.z.read(name))

    with open(os.path.join(out, "blockstates.json"), "w") as f:
        json.dump(states, f, separators=(",", ":"))
    with open(os.path.join(out, "models.json"), "w") as f:
        json.dump(models, f, separators=(",", ":"))
    with open(os.path.join(out, "entity_textures.json"), "w") as f:
        json.dump(ent_tex, f, separators=(",", ":"))
    print(f"{len(states)} blockstates, {len(models)} models, {len(ent_tex)} entity textures, {len(used)} textures")


if __name__ == "__main__":
    main()
