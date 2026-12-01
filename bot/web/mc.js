// the game's textures for the page: block faces (tinted like the game does for a plains biome), item icons (flat
// sprites, or a small isometric cube for blocks), HUD sprites. everything comes from web/mc/, made by
// tools/webassets/extract_textures.py from the client jar.

const images = new Map();
let meta = null, metaLoading = null;

export function img(path) {
  if (!images.has(path)) {
    images.set(path, new Promise((ok) => {
      const i = new Image();
      i.onload = () => ok(i);
      i.onerror = () => ok(null);
      i.src = path;
    }));
  }
  return images.get(path);
}

export const texUrl = (tex) => `mc/${tex}.png`;

/**
 * blocks.json, items.json, tints.json and the biome tint colours sampled from the colormaps. every caller shares the
 * one download (the first icons all ask at once); a failed one is tried again next time.
 */
export function load() {
  if (meta) return Promise.resolve(meta);
  if (!metaLoading) metaLoading = loadMeta().catch((e) => { metaLoading = null; throw e; });
  return metaLoading;
}

async function loadMeta() {
  const [blocks, items, tints] = await Promise.all(
    ["blocks", "items", "tints"].map((n) => fetch(`mc/${n}.json`).then((r) => r.json())));
  // GrassColor / FoliageColor.get: the colormap pixel at (1 - temperature, 1 - downfall * temperature)
  const sample = async (map) => {
    const i = await img(texUrl("colormap/" + map));
    if (!i) return 0x7fb238;
    const c = document.createElement("canvas");
    c.width = i.width; c.height = i.height;
    const g = c.getContext("2d");
    g.drawImage(i, 0, 0);
    const x = Math.floor((1 - tints.temperature) * 255), y = Math.floor((1 - tints.downfall * tints.temperature) * 255);
    const [r, gg, b] = g.getImageData(x, y, 1, 1).data;
    return (r << 16) | (gg << 8) | b;
  };
  const colors = {
    grass: await sample("grass"), foliage: await sample("foliage"), dry_foliage: await sample("dry_foliage"), water: tints.water,
    sky: tints.sky, fog: tints.fog,
  };
  meta = { blocks, items, colors };
  return meta;
}

function tintRgb(tint) {
  if (tint == null) return null;
  const n = typeof tint === "number" ? tint : meta.colors[tint];
  return n == null ? null : [(n >> 16) & 255, (n >> 8) & 255, n & 255];
}

/** draws one face (its texture layers, each multiplied by its tint) into g at x, y, size s. */
export async function drawFace(g, layers, x, y, s) {
  for (const [tex, tint] of layers) {
    const i = await img(texUrl(tex));
    if (!i) continue;
    const t = document.createElement("canvas");
    t.width = 16; t.height = 16;
    const tg = t.getContext("2d");
    tg.imageSmoothingEnabled = false;
    tg.drawImage(i, 0, 0, i.width, i.width, 0, 0, 16, 16);   // animated strips: the first frame
    const rgb = tintRgb(tint);
    if (rgb) {
      const d = tg.getImageData(0, 0, 16, 16);
      for (let p = 0; p < d.data.length; p += 4) {
        d.data[p] = d.data[p] * rgb[0] / 255; d.data[p + 1] = d.data[p + 1] * rgb[1] / 255; d.data[p + 2] = d.data[p + 2] * rgb[2] / 255;
      }
      tg.putImageData(d, 0, 0);
    }
    g.imageSmoothingEnabled = false;
    g.drawImage(t, x, y, s, s);
  }
}

/** a block's faces {up, down, side} or null. */
export const blockFaces = (name) => (meta && meta.blocks[name]) || null;

const icons = new Map();
/** an item's icon as an image URL (a flat sprite, or a rendered cube for a block item), or null. */
export function itemIcon(name) {
  if (!name) return Promise.resolve(null);
  if (!icons.has(name)) {
    const p = (async () => {
      await load();
      const it = meta.items[name];
      if (!it) return meta.blocks[name] ? cube(name) : null;
      if (it.tex) return texUrl(it.tex);
      return cube(it.block);
    })();
    // (a failure, the data not loading say, is not kept: the next call tries again)
    icons.set(name, p.catch((e) => { icons.delete(name); throw e; }));
  }
  return icons.get(name);
}

/** a small isometric cube of a block (top, left and right faces shaded like the game's inventory). */
async function cube(block) {
  const f = blockFaces(block);
  if (!f) return null;
  const S = 64, c = document.createElement("canvas");
  c.width = S; c.height = S;
  const g = c.getContext("2d");
  g.imageSmoothingEnabled = false;
  const face = async (layers, shade, transform) => {
    const t = document.createElement("canvas");
    t.width = 16; t.height = 16;
    await drawFace(t.getContext("2d"), layers, 0, 0, 16);
    g.save();
    g.setTransform(...transform);
    g.drawImage(t, 0, 0);
    if (shade < 1) { g.globalCompositeOperation = "source-atop"; g.fillStyle = `rgba(0,0,0,${1 - shade})`; g.fillRect(0, 0, 16, 16); }
    g.restore();
  };
  // a 16 unit cube projected: top is a rhombus, the two visible sides are parallelograms
  const u = S / 32;
  await face(f.up, 1.0, [u, u * 0.5, -u, u * 0.5, S / 2, 0]);
  await face(f.side, 0.8, [u, u * 0.5, 0, u, 0, u * 8]);
  await face(f.side, 0.6, [u, -u * 0.5, 0, u, S / 2, u * 16]);
  return c.toDataURL();
}

/** an entity's icon: its spawn egg (players get none). */
export const mobIcon = (type) => itemIcon(type + "_spawn_egg");
