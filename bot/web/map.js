// tobenate map tab: every chunk the bots have loaded, drawn top down with the game's map colours (the server draws
// regions of 32x32 chunks as PNGs, /api/map/region), and on it what the fleet knows (bots, players, the home, beds,
// the stash, enemy bases, places, what each bot remembers, deaths) plus markers people put down. drag to pan, wheel or
// pinch to zoom, right click (or "Mark") to put a marker down, drag a marker to move it. names are set as text.
import { itemIcon } from "./mc.js";

const $ = (id) => document.getElementById(id);

function h(sel, attrs, ...kids) {
  const [tag, ...cls] = sel.split(".");
  const el = document.createElement(tag || "div");
  if (cls.length) el.className = cls.join(" ");
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v == null || v === false) continue;
    if (k === "text") el.textContent = v;
    else if (k === "html") el.innerHTML = v;   // (only ever our own constant icons)
    else if (k.startsWith("on")) el.addEventListener(k.slice(2), v);
    else el.setAttribute(k, v === true ? "" : v);
  }
  for (const k of kids) if (k != null && k !== false) el.append(k);
  return el;
}

const svg = (body) => `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">${body}</svg>`;

/** what a marker can be. */
const KINDS = {
  finding: { label: "Finding", color: "#5eead4", icon: svg('<path d="M6 3h12l4 6-10 12L2 9z"/><path d="M2 9h20M12 21 8 9l4-6 4 6z"/>') },
  base: { label: "Base", color: "#fbbf24", icon: svg('<path d="M3 11 12 4l9 7"/><path d="M5 10v10h14V10"/><path d="M10 20v-6h4v6"/>') },
  danger: { label: "Danger", color: "#f87171", icon: svg('<path d="M12 3 2 20h20z"/><path d="M12 10v4M12 17.5v.01"/>') },
  loot: { label: "Loot", color: "#c084fc", icon: svg('<rect x="3" y="8" width="18" height="12" rx="1"/><path d="M3 12h18M5 8V5h14v3M11 12v3h2v-3"/>') },
  portal: { label: "Portal", color: "#a78bfa", icon: svg('<rect x="6" y="2" width="12" height="20" rx="1"/><path d="M9 6c3 3 3 9 0 12M15 6c-3 3-3 9 0 12"/>') },
  farm: { label: "Farm", color: "#4ade80", icon: svg('<path d="M12 21V10"/><path d="M12 13c-4 0-6-3-6-7 4 0 6 3 6 7zM12 10c0-4 2-7 6-7 0 4-2 7-6 7z"/>') },
  note: { label: "Note", color: "#d6d6d6", icon: svg('<path d="M5 4h14v12l-4 4H5z"/><path d="M15 20v-4h4M8 9h8M8 13h5"/>') },
};
const kindOf = (k) => KINDS[k] || KINDS.note;

/** the game item drawn for a thing the fleet found (its icon comes from the game's textures). */
const PLACE_ICON = { nether_portal: "obsidian", portal_frame: "obsidian", fortress: "nether_bricks", warped_forest: "warped_nylium",
  end_portal: "end_portal_frame", stronghold: "ender_eye", stash: "chest", bed: "red_bed" };
const placeName = (n) => n.replace(/^portal_/, "portal to ").replace(/_/g, " ");
const DIMS = { overworld: "Overworld", the_nether: "Nether", the_end: "End" };

/** the layers that can be turned off, in the order the side panel lists them. */
const LAYERS = [
  ["bots", "Bots"], ["players", "Players"], ["home", "Fleet home"], ["bases", "Enemy bases"], ["places", "Places found"],
  ["memory", "Bot memory"], ["deaths", "Deaths"], ["markers", "Your markers"],
];

const ago = (s) => (s < 60 ? `${s}s` : s < 3600 ? `${Math.floor(s / 60)}m` : s < 86400 ? `${Math.floor(s / 3600)}h` : `${Math.floor(s / 86400)}d`);
const store = {
  get(k, d) { try { const v = localStorage.getItem("tobenate.map." + k); return v == null ? d : JSON.parse(v); } catch { return d; } },
  set(k, v) { try { localStorage.setItem("tobenate.map." + k, JSON.stringify(v)); } catch { /* private window */ } },
};

const MIN_K = 1 / 32, MAX_K = 32;

export function createMap({ toast }) {
  const stage = $("mapStage"), canvas = $("mapCanvas"), pins = $("mapPins"), pop = $("mapPop");
  const g = canvas.getContext("2d");
  const st = {
    active: false,
    server: store.get("server", ""),
    dim: store.get("dim", "overworld"),
    view: { x: 0, z: 0, k: 1 },
    placed: false,           // the view was set (saved, or centred once on what there is)
    region: 512,
    regions: new Map(),      // "rx,rz" -> { v, want, img, loading }
    loading: 0,
    index: null,
    known: null,
    markers: [],
    layers: new Set(store.get("layers", LAYERS.map((l) => l[0]))),
    marking: false,
    filter: "all",
    search: "",
    follow: "",
    pinEls: new Map(),
    w: 0, h: 0, dpr: 1,
    frame: 0,
    timers: [],
    hatch: null,
    editing: null,           // the marker in the editor (unsaved: no id)
    flying: null,
  };

  // ---------------------------------------------------------------- talking to the manager

  const qs = () => "server=" + encodeURIComponent(st.server) + "&dim=" + encodeURIComponent(st.dim);

  async function getJson(path) {
    const r = await fetch(path, { cache: "no-store" });
    if (!r.ok) throw new Error(r.status + "");
    return r.json();
  }

  async function post(path, body) {
    try {
      const r = await fetch(path, { method: "POST", headers: { "Content-Type": "application/json", "X-Tobenate": "1" }, body: JSON.stringify(body) });
      const d = await r.json();
      if (!d.ok) { toast(d.error || "That did not work", true); return null; }
      return d.result;
    } catch (e) {
      toast("Could not reach the bot manager: " + e.message, true);
      return null;
    }
  }

  // each poll is one loop: called while it runs (a tab switch, another server), it runs again right after that one
  const busy = [false, false], again = [false, false];
  async function pollIndex() {
    clearTimeout(st.timers[0]);
    if (busy[0]) { again[0] = true; return; }
    busy[0] = true;
    if (st.active) {
      try {
        const d = await getJson("/api/map/index?" + qs());
        // (first visit: the server the manager points bots at)
        if (!st.server) { st.server = d.server; loadMarkers(); pollKnown(); }
        if (d.server === st.server && d.dim === st.dim) applyIndex(d);
        $("mapConn").hidden = true;
      } catch {
        $("mapConn").hidden = false;
      }
    }
    busy[0] = false;
    if (again[0]) { again[0] = false; pollIndex(); return; }
    st.timers[0] = setTimeout(pollIndex, st.active ? 2500 : 10000);
  }

  async function pollKnown() {
    clearTimeout(st.timers[1]);
    if (busy[1]) { again[1] = true; return; }
    busy[1] = true;
    if (st.active && st.server) {
      try {
        const d = await getJson("/api/map/known?" + qs());
        st.known = d;
        if (st.follow) {
          const b = (d.bots || []).find((x) => x.name === st.follow);
          if (b) flyTo(b.x, b.z, st.view.k, 600);
        }
        renderPins();
        renderSide();
      } catch { /* the index poll says so */ }
    }
    busy[1] = false;
    if (again[1]) { again[1] = false; pollKnown(); return; }
    st.timers[1] = setTimeout(pollKnown, st.active ? 1500 : 10000);
  }

  async function loadMarkers() {
    if (!st.server) return;
    try {
      st.markers = await getJson("/api/map/markers?" + qs());
      renderPins();
      renderSide();
    } catch { /* later */ }
  }

  function applyIndex(d) {
    st.index = d;
    st.region = d.region || 512;
    const seen = new Set();
    for (const [rx, rz, v] of d.regions) {
      const key = rx + "," + rz;
      seen.add(key);
      const r = st.regions.get(key);
      if (!r) st.regions.set(key, { rx, rz, v, img: null, imgV: -1, loading: false });
      else r.v = v;
    }
    for (const k of [...st.regions.keys()]) if (!seen.has(k)) st.regions.delete(k);
    renderHead();
    // the first time there is something: start where the bots are (or the middle of what they have seen)
    if (!st.placed) {
      st.placed = true;
      const saved = store.get("view." + st.server + "." + st.dim, null);
      if (saved) st.view = saved;
      else centreOnContent(false);
    }
    draw();
  }

  // ---------------------------------------------------------------- the view

  function resize() {
    const r = stage.getBoundingClientRect();
    st.dpr = window.devicePixelRatio || 1;
    st.w = r.width; st.h = r.height;
    canvas.width = Math.round(r.width * st.dpr);
    canvas.height = Math.round(r.height * st.dpr);
    canvas.style.width = r.width + "px";
    canvas.style.height = r.height + "px";
    draw();
  }

  const toScreen = (x, z) => [(x - st.view.x) * st.view.k + st.w / 2, (z - st.view.z) * st.view.k + st.h / 2];
  const toWorld = (sx, sy) => [(sx - st.w / 2) / st.view.k + st.view.x, (sy - st.h / 2) / st.view.k + st.view.z];

  let saveTimer = 0;
  function viewChanged() {
    clearTimeout(saveTimer);
    saveTimer = setTimeout(() => store.set("view." + st.server + "." + st.dim, st.view), 400);
    draw();
  }

  function zoomAt(sx, sy, k) {
    k = Math.max(MIN_K, Math.min(MAX_K, k));
    const [wx, wz] = toWorld(sx, sy);
    st.view.k = k;
    st.view.x = wx - (sx - st.w / 2) / k;
    st.view.z = wz - (sy - st.h / 2) / k;
    viewChanged();
  }

  function flyTo(x, z, k = st.view.k, ms = 380) {
    const from = { ...st.view }, to = { x, z, k: Math.max(MIN_K, Math.min(MAX_K, k)) };
    const t0 = performance.now();
    st.flying = (now) => {
      const t = Math.min(1, (now - t0) / ms), e = 1 - Math.pow(1 - t, 3);
      // (zoom in log space, so a big zoom change feels even)
      st.view.k = Math.exp(Math.log(from.k) + (Math.log(to.k) - Math.log(from.k)) * e);
      st.view.x = from.x + (to.x - from.x) * e;
      st.view.z = from.z + (to.z - from.z) * e;
      if (t >= 1) { st.flying = null; viewChanged(); }
    };
    draw();
  }

  function contentBounds() {
    const R = st.region;
    let x0 = Infinity, z0 = Infinity, x1 = -Infinity, z1 = -Infinity;
    for (const r of st.regions.values()) {
      x0 = Math.min(x0, r.rx * R); z0 = Math.min(z0, r.rz * R);
      x1 = Math.max(x1, (r.rx + 1) * R); z1 = Math.max(z1, (r.rz + 1) * R);
    }
    return x0 === Infinity ? null : [x0, z0, x1, z1];
  }

  function centreOnContent(animate = true) {
    const bot = st.known && (st.known.bots || [])[0];
    const b = contentBounds();
    let x = 0, z = 0, k = 1;
    if (b) {
      x = (b[0] + b[2]) / 2; z = (b[1] + b[3]) / 2;
      k = Math.min(st.w / (b[2] - b[0]), st.h / (b[3] - b[1])) * 0.9 || 1;
    } else if (bot) { x = bot.x; z = bot.z; }
    if (animate) flyTo(x, z, k);
    else { st.view = { x, z, k: Math.max(MIN_K, Math.min(MAX_K, k)) }; viewChanged(); }
  }

  // ---------------------------------------------------------------- drawing

  function draw() {
    if (st.frame) return;
    st.frame = requestAnimationFrame((now) => {
      st.frame = 0;
      if (st.flying) { st.flying(now); if (st.flying) draw(); }
      paint();
      placePins();
    });
  }

  function hatch() {
    if (st.hatch) return st.hatch;
    const c = document.createElement("canvas");
    c.width = c.height = 12;
    const cg = c.getContext("2d");
    cg.fillStyle = "#0a0a0a";
    cg.fillRect(0, 0, 12, 12);
    cg.strokeStyle = "rgba(255,255,255,0.035)";
    cg.lineWidth = 1;
    cg.beginPath(); cg.moveTo(0, 12); cg.lineTo(12, 0); cg.stroke();
    st.hatch = g.createPattern(c, "repeat");
    return st.hatch;
  }

  function paint() {
    if (!st.w) return;
    const { k } = st.view, R = st.region;
    g.setTransform(st.dpr, 0, 0, st.dpr, 0, 0);
    g.fillStyle = hatch();
    g.fillRect(0, 0, st.w, st.h);

    // the regions on screen; the ones not fetched yet (or out of date) get fetched, the old picture stays meanwhile
    const [wx0, wz0] = toWorld(0, 0), [wx1, wz1] = toWorld(st.w, st.h);
    const rx0 = Math.floor(wx0 / R), rz0 = Math.floor(wz0 / R), rx1 = Math.floor(wx1 / R), rz1 = Math.floor(wz1 / R);
    g.imageSmoothingEnabled = k < 1;
    g.imageSmoothingQuality = "medium";
    const want = [];
    for (let rz = rz0; rz <= rz1; rz++)
      for (let rx = rx0; rx <= rx1; rx++) {
        const r = st.regions.get(rx + "," + rz);
        if (!r) continue;
        if (r.img) {
          const [sx, sy] = toScreen(rx * R, rz * R);
          // (a hair of overlap: no seams between regions when zoomed out)
          g.drawImage(r.img, Math.floor(sx), Math.floor(sy), Math.ceil(R * k) + 1, Math.ceil(R * k) + 1);
        }
        if (r.imgV !== r.v && !r.loading) want.push(r);
      }
    const cx = (rx0 + rx1) / 2, cz = (rz0 + rz1) / 2;
    want.sort((a, b) => Math.hypot(a.rx - cx, a.rz - cz) - Math.hypot(b.rx - cx, b.rz - cz));
    for (const r of want) { if (st.loading >= 6) break; fetchRegion(r); }

    grid(wx0, wz0, wx1, wz1);
  }

  function fetchRegion(r) {
    r.loading = true;
    st.loading++;
    const v = r.v, server = st.server, dim = st.dim;
    const img = new Image();
    img.onload = img.onerror = () => {
      st.loading--;
      r.loading = false;
      if (server !== st.server || dim !== st.dim) return;
      if (img.naturalWidth) { r.img = img; }
      r.imgV = v;
      draw();
    };
    img.src = `/api/map/region?${qs()}&rx=${r.rx}&rz=${r.rz}&v=${v}`;
  }

  /** lines every so many blocks (a step that leaves them 90+ px apart), chunk lines close up, labels along two edges. */
  function grid(wx0, wz0, wx1, wz1) {
    const { k } = st.view;
    let step = 16;
    while (step * k < 90) step *= 2;
    g.lineWidth = 1;
    if (k >= 3) {
      g.strokeStyle = "rgba(0,0,0,0.16)";
      g.beginPath();
      for (let x = Math.ceil(wx0 / 16) * 16; x <= wx1; x += 16) { const sx = Math.round(toScreen(x, 0)[0]) + 0.5; g.moveTo(sx, 0); g.lineTo(sx, st.h); }
      for (let z = Math.ceil(wz0 / 16) * 16; z <= wz1; z += 16) { const sy = Math.round(toScreen(0, z)[1]) + 0.5; g.moveTo(0, sy); g.lineTo(st.w, sy); }
      g.stroke();
    }
    g.strokeStyle = "rgba(255,255,255,0.07)";
    g.beginPath();
    const xs = [], zs = [];
    for (let x = Math.ceil(wx0 / step) * step; x <= wx1; x += step) { const sx = Math.round(toScreen(x, 0)[0]) + 0.5; xs.push([x, sx]); g.moveTo(sx, 0); g.lineTo(sx, st.h); }
    for (let z = Math.ceil(wz0 / step) * step; z <= wz1; z += step) { const sy = Math.round(toScreen(0, z)[1]) + 0.5; zs.push([z, sy]); g.moveTo(0, sy); g.lineTo(st.w, sy); }
    g.stroke();
    // the origin
    const [ox, oz] = toScreen(0, 0);
    if (ox > -10 && ox < st.w + 10 && oz > -10 && oz < st.h + 10) {
      g.strokeStyle = "rgba(255,255,255,0.35)";
      g.beginPath(); g.moveTo(ox - 6, oz); g.lineTo(ox + 6, oz); g.moveTo(ox, oz - 6); g.lineTo(ox, oz + 6); g.stroke();
    }
    g.font = '500 10px "IBM Plex Mono", monospace';
    g.fillStyle = "rgba(255,255,255,0.42)";
    g.textBaseline = "top";
    for (const [x, sx] of xs) g.fillText(String(x), sx + 4, st.h - 16);
    for (const [z, sy] of zs) g.fillText(String(z), 6, sy + 3);
  }

  // ---------------------------------------------------------------- pins: what the fleet knows, and the markers

  /** everything that goes on the map now, as { id, layer, x, z, cls, ... }. */
  function things() {
    const out = [], d = st.known || {};
    const on = (l) => st.layers.has(l);
    if (on("markers")) for (const m of st.markers) out.push({ id: "m:" + m.id, layer: "markers", x: m.x + 0.5, z: m.z + 0.5, marker: m });
    if (on("home")) {
      if (d.home) out.push({ id: "home", layer: "home", x: d.home.x + 0.5, z: d.home.z + 0.5, cls: "home", glyph: KINDS.base.icon, label: "Home", info: [`Founded by ${d.home.by}`], y: d.home.y });
      for (const b of d.beds || []) out.push({ id: "bed:" + b.bot, layer: "home", x: b.x + 0.5, z: b.z + 0.5, cls: "item small", item: "red_bed", label: `${b.bot}'s bed`, y: b.y, minK: 0.5 });
      for (const c of d.stash || []) {
        const items = Object.entries(c.items || {}).sort((a, b) => b[1] - a[1]);
        out.push({ id: `stash:${c.x},${c.y},${c.z}`, layer: "home", x: c.x + 0.5, z: c.z + 0.5, cls: "item small", item: "chest", label: "Stash chest", y: c.y, minK: 0.5,
          info: items.length ? items.slice(0, 8).map(([n, q]) => `${q} × ${n.replace(/_/g, " ")}`) : ["Empty"] });
      }
      if (d.farm) out.push({ id: "farm", layer: "home", x: d.farm.x + 0.5, z: d.farm.z + 0.5, cls: "item small", item: "wheat", label: "Farm", y: d.farm.y, minK: 0.35 });
    }
    if (on("bases")) for (const b of d.bases || []) {
      const who = b.owners && b.owners.length ? b.owners.join(", ") : "Unknown";
      out.push({ id: `base:${b.x},${b.z}`, layer: "bases", x: b.x + 0.5, z: b.z + 0.5, cls: "base", label: who + (b.owners && b.owners.length ? "'s base" : " base"), y: b.y,
        info: [`${b.containers} containers · ${b.beds} beds`, `Heat ${b.heat}`] });
    }
    if (on("places")) for (const p of d.places || []) out.push({ id: "place:" + p.name, layer: "places", x: p.x + 0.5, z: p.z + 0.5, cls: "item" + (p.guess ? " guess" : ""),
      item: PLACE_ICON[p.name] || p.name, label: placeName(p.name) + (p.guess ? " (estimate)" : ""), y: p.y, info: [`Found by ${p.by}`] });
    if (on("memory")) {
      const seen = new Set();
      for (const m of d.memory || []) {
        const key = `${m.kind}:${m.x},${m.y},${m.z}`;
        if (seen.has(key)) continue;
        seen.add(key);
        out.push({ id: "mem:" + key, layer: "memory", x: m.x + 0.5, z: m.z + 0.5, cls: "item tiny", item: PLACE_ICON[m.kind] || m.kind, label: placeName(m.kind), y: m.y, minK: 1.5,
          info: [`Known to ${m.bot}${m.ours ? " (placed it)" : ""}`] });
      }
      for (const w of d.waypoints || []) {
        if (w.name.startsWith("arrived_")) continue;
        out.push({ id: `wp:${w.bot}:${w.name}`, layer: "memory", x: w.x + 0.5, z: w.z + 0.5, cls: "wp", label: placeName(w.name), y: w.y, minK: 1, info: [`${w.bot}'s waypoint`] });
      }
    }
    if (on("deaths")) for (const [i, w] of (d.deaths || []).entries())
      out.push({ id: `death:${w.bot}:${i}`, layer: "deaths", x: w.x + 0.5, z: w.z + 0.5, cls: "death", label: `${w.bot} died`, y: w.y, minK: 0.5 });
    if (on("players")) for (const p of d.players || [])
      out.push({ id: "pl:" + p.name, layer: "players", x: p.x + 0.5, z: p.z + 0.5, cls: "player" + (p.ago > 60 ? " old" : ""), label: p.name, y: p.y, always: true,
        info: [`Seen ${ago(p.ago)} ago${p.by ? " by " + p.by : ""}`, p.health != null ? `Health ${p.health}` : null, p.gear != null ? `Gear ${p.gear}` : null].filter(Boolean) });
    if (on("bots")) for (const b of d.bots || [])
      out.push({ id: "bot:" + b.name, layer: "bots", x: b.x, z: b.z, cls: "bot" + (b.dead ? " dead" : ""), label: b.name, y: Math.round(b.y), always: true, bot: b.name,
        info: [b.doing, b.target ? `Fighting ${b.target}` : null, `Health ${b.health}`].filter(Boolean) });
    return out;
  }

  function renderPins() {
    const list = things();
    const keep = new Set();
    for (const t of list) {
      keep.add(t.id);
      let el = st.pinEls.get(t.id);
      const sig = JSON.stringify([t.cls, t.label, t.item, t.marker && [t.marker.kind, t.marker.label]]);
      if (!el || el.dataset.sig !== sig) {
        const fresh = t.marker ? markerEl(t.marker) : thingEl(t);
        fresh.dataset.sig = sig;
        if (el) el.replaceWith(fresh); else pins.append(fresh);
        el = fresh;
        st.pinEls.set(t.id, el);
      }
      el._t = t;
    }
    for (const [id, el] of st.pinEls) if (!keep.has(id)) { el.remove(); st.pinEls.delete(id); }
    placePins();
  }

  function thingEl(t) {
    const el = h("div.pin." + t.cls.split(" ").join("."), { "data-layer": t.layer });
    if (t.item) {
      const img = h("img", { alt: "", draggable: "false" });
      itemIcon(t.item).then((u) => { if (u) img.src = u; else img.replaceWith(h("i.dot")); });
      el.append(img);
    } else if (t.glyph) el.append(h("span.glyph", { html: t.glyph }));
    else el.append(h("i.dot"));
    if (t.label) el.append(h("span.lbl", { text: t.label }));
    el.addEventListener("click", (ev) => { ev.stopPropagation(); showInfo(t); });
    return el;
  }

  function markerEl(m) {
    const k = kindOf(m.kind);
    const el = h("div.pin.marker", { "data-layer": "markers", style: `--c:${k.color}` },
      h("span.head", { html: k.icon }), m.label ? h("span.lbl", { text: m.label }) : null);
    // drag to move it; a click (no drag) opens it
    el.addEventListener("pointerdown", (ev) => {
      if (ev.button !== 0) return;
      ev.stopPropagation();
      el.setPointerCapture(ev.pointerId);
      const sx = ev.clientX, sy = ev.clientY, mm = el._t.marker;
      let moved = false;
      const move = (e) => {
        if (!moved && Math.hypot(e.clientX - sx, e.clientY - sy) < 4) return;
        moved = true;
        el.classList.add("dragging");
        const r = stage.getBoundingClientRect();
        const [wx, wz] = toWorld(e.clientX - r.left, e.clientY - r.top);
        el._t.x = Math.floor(wx) + 0.5; el._t.z = Math.floor(wz) + 0.5;
        placePins();
      };
      const up = async () => {
        el.removeEventListener("pointermove", move);
        el.removeEventListener("pointerup", up);
        el.removeEventListener("pointercancel", up);
        el.classList.remove("dragging");
        if (!moved) { openEditor(mm); return; }
        const saved = await post("/api/map/markers/save", { ...mm, x: Math.floor(el._t.x), z: Math.floor(el._t.z) });
        if (saved) toast(`Moved "${saved.label || kindOf(saved.kind).label}" to ${saved.x} ${saved.z}`);
        loadMarkers();
      };
      el.addEventListener("pointermove", move);
      el.addEventListener("pointerup", up);
      el.addEventListener("pointercancel", up);
    });
    el.addEventListener("click", (ev) => ev.stopPropagation());
    return el;
  }

  function placePins() {
    const { k } = st.view;
    for (const el of st.pinEls.values()) {
      const t = el._t;
      const [sx, sy] = toScreen(t.x, t.z);
      const off = sx < -60 || sy < -60 || sx > st.w + 60 || sy > st.h + 60;
      const tooFar = t.minK && k < t.minK;
      el.hidden = off || tooFar;
      if (el.hidden) continue;
      el.style.transform = `translate(${sx}px, ${sy}px)`;
      // labels once there is room for them (bots, players and markers always)
      el.classList.toggle("quiet", !t.always && !t.marker && k < 0.6);
    }
    const ghost = $("mapGhost");
    ghost.hidden = !(st.editing && !st.editing.id && !pop.hidden);
    if (!ghost.hidden) { const [gx, gy] = toScreen(st.editing.x + 0.5, st.editing.z + 0.5); ghost.style.transform = `translate(${gx}px, ${gy}px)`; }
    if (st.editing && !pop.hidden) placePop(st.editing.x + 0.5, st.editing.z + 0.5);
    else if (st.infoAt && !pop.hidden) placePop(st.infoAt[0], st.infoAt[1]);
  }

  // ---------------------------------------------------------------- the popover: a thing's card, or the marker editor

  function placePop(x, z) {
    const [sx, sy] = toScreen(x, z);
    const pw = pop.offsetWidth, ph = pop.offsetHeight;
    let left = sx + 16, top = sy - ph / 2;
    if (left + pw > st.w - 12) left = sx - pw - 16;
    left = Math.max(12, Math.min(st.w - pw - 12, left));
    top = Math.max(12, Math.min(st.h - ph - 12, top));
    pop.style.transform = `translate(${left}px, ${top}px)`;
  }

  function closePop() {
    pop.hidden = true;
    st.editing = null;
    st.infoAt = null;
    $("mapGhost").hidden = true;
  }

  function showInfo(t) {
    st.editing = null;
    st.infoAt = [t.x, t.z];
    const coords = `${Math.floor(t.x)}${t.y != null ? " " + t.y : ""} ${Math.floor(t.z)}`;
    pop.replaceChildren(
      h("div.ptitle", {}, h("b", { text: t.label || "" }), h("button.ghost.x", { "aria-label": "Close", onclick: closePop, text: "×" })),
      h("div.pcoords.mono", { text: coords, title: "Click to copy", onclick: () => copy(coords) }),
      ...(t.info || []).map((line) => h("div.pline", { text: line })),
      h("div.pacts", {},
        t.bot ? h("a.btn", { href: "/b/" + encodeURIComponent(t.bot) + "/plan" , text: "Open bot" }) : null,
        t.bot ? h("button", { text: st.follow === t.bot ? "Stop following" : "Follow", onclick: () => { setFollow(st.follow === t.bot ? "" : t.bot); closePop(); } }) : null,
        h("button", { text: "Mark here", onclick: () => openEditor({ x: Math.floor(t.x), y: t.y ?? null, z: Math.floor(t.z), kind: t.layer === "bases" ? "base" : t.layer === "players" ? "danger" : "finding", label: t.label || "", note: "" }) }),
      ),
    );
    pop.hidden = false;
    placePop(t.x, t.z);
  }

  function openEditor(m) {
    st.infoAt = null;
    st.editing = { ...m };
    const e = st.editing;
    const chips = h("div.kinds", { role: "radiogroup", "aria-label": "Kind" },
      ...Object.entries(KINDS).map(([key, k]) => h("button.kind" + (e.kind === key ? ".on" : ""), {
        type: "button", role: "radio", "aria-checked": e.kind === key ? "true" : "false", title: k.label, style: `--c:${k.color}`,
        onclick: (ev) => {
          e.kind = key;
          chips.querySelectorAll(".kind").forEach((c) => { c.classList.toggle("on", c === ev.currentTarget); c.setAttribute("aria-checked", c === ev.currentTarget ? "true" : "false"); });
        },
      }, h("span.glyph", { html: k.icon }), h("span", { text: k.label }))));
    const label = h("input", { type: "text", value: e.label || "", placeholder: "Name it, e.g. Diamonds at the ravine", maxlength: "60", spellcheck: "false" });
    const note = h("textarea", { rows: "3", placeholder: "Notes (optional)", maxlength: "500" });
    note.value = e.note || "";
    const num = (v, ph) => h("input.mono", { type: "number", value: v ?? "", placeholder: ph, step: "1" });
    const ix = num(e.x, "X"), iy = num(e.y, "Y"), iz = num(e.z, "Z");
    const form = h("form.editor", { autocomplete: "off" },
      h("div.ptitle", {}, h("b", { text: e.id ? "Edit marker" : "New marker" }), h("button.ghost.x", { type: "button", "aria-label": "Close", onclick: closePop, text: "×" })),
      chips, label, note,
      h("div.xyz", {}, h("label", {}, h("span", { text: "X" }), ix), h("label", {}, h("span", { text: "Y" }), iy), h("label", {}, h("span", { text: "Z" }), iz)),
      h("div.pacts", {},
        e.id ? h("button.danger.ghost", { type: "button", text: "Delete", onclick: async () => {
          if (await post("/api/map/markers/delete", { id: e.id })) { toast("Marker deleted"); closePop(); loadMarkers(); }
        } }) : null,
        h("span.grow"),
        h("button", { type: "button", text: "Cancel", onclick: closePop }),
        h("button.primary", { type: "submit", text: "Save" })),
    );
    form.addEventListener("submit", async (ev) => {
      ev.preventDefault();
      const x = parseInt(ix.value, 10), z = parseInt(iz.value, 10), y = iy.value === "" ? null : parseInt(iy.value, 10);
      if (!Number.isFinite(x) || !Number.isFinite(z)) { toast("A marker needs an X and a Z", true); return; }
      const saved = await post("/api/map/markers/save", { id: e.id || null, server: st.server, dim: st.dim, x, y, z, kind: e.kind, label: label.value, note: note.value });
      if (!saved) return;
      toast(e.id ? "Marker saved" : `Marked "${saved.label || kindOf(saved.kind).label}"`);
      closePop();
      setMarking(false);
      await loadMarkers();
    });
    form.addEventListener("keydown", (ev) => { if (ev.key === "Escape") { ev.stopPropagation(); closePop(); } });
    [ix, iz].forEach((i) => i.addEventListener("change", () => { e.x = parseInt(ix.value, 10) || 0; e.z = parseInt(iz.value, 10) || 0; placePins(); }));
    pop.replaceChildren(form);
    pop.hidden = false;
    placePins();
    setTimeout(() => label.focus(), 0);
  }

  function copy(text) {
    navigator.clipboard?.writeText(text).then(() => toast("Copied " + text), () => {});
  }

  // ---------------------------------------------------------------- the side panel and the bars

  function renderHead() {
    const d = st.index;
    if (!d) return;
    // servers: only worth a picker with more than one
    const sp = $("mapServer");
    const servers = d.servers || [];
    sp.hidden = servers.length < 2;
    const skey = servers.join("|") + "|" + st.server;
    if (sp.dataset.key !== skey) {
      sp.dataset.key = skey;
      sp.replaceChildren(...servers.map((s) => h("option", { value: s, text: s, selected: s === st.server })));
    }
    // dimensions: the three, and any other one the bots have mapped
    const dims = [...new Set(["overworld", "the_nether", "the_end", ...d.worlds.filter((w) => w.server === st.server).map((w) => w.dim)])];
    const chunksOf = (dim) => (d.worlds.find((w) => w.server === st.server && w.dim === dim) || {}).chunks || 0;
    const seg = $("mapDims");
    const dkey = dims.map((x) => x + chunksOf(x)).join("|") + st.dim;
    if (seg.dataset.key !== dkey) {
      seg.dataset.key = dkey;
      seg.replaceChildren(...dims.map((dim) => h("button" + (dim === st.dim ? ".on" : ""), {
        type: "button", "data-dim": dim, title: chunksOf(dim) ? `${chunksOf(dim).toLocaleString()} chunks mapped` : "Nothing mapped here yet",
        onclick: () => setDim(dim),
      }, DIMS[dim] || dim.replace(/_/g, " "), chunksOf(dim) ? null : h("i.none"))));
    }
    const chunks = d.chunks || 0;
    const km2 = (chunks * 256) / 1e6;
    $("mapStats").replaceChildren(
      h("span.kpi", {}, h("b", { text: chunks.toLocaleString() }), " chunks"),
      h("span.kpi", {}, h("b", { text: km2 >= 1 ? km2.toFixed(1) : (chunks * 256).toLocaleString() }), km2 >= 1 ? " km²" : " blocks²"),
    );
    $("mapEmpty").hidden = chunks > 0;
  }

  function counts() {
    const d = st.known || {};
    return {
      bots: (d.bots || []).length, players: (d.players || []).length,
      home: (d.home ? 1 : 0) + (d.beds || []).length + (d.stash || []).length + (d.farm ? 1 : 0),
      bases: (d.bases || []).length, places: (d.places || []).length,
      memory: new Set((d.memory || []).map((m) => `${m.kind}:${m.x},${m.y},${m.z}`)).size + (d.waypoints || []).filter((w) => !w.name.startsWith("arrived_")).length,
      deaths: (d.deaths || []).length, markers: st.markers.length,
    };
  }

  function renderSide() {
    // layers
    const c = counts();
    const box = $("mapLayers");
    if (!box.children.length) {
      box.replaceChildren(...LAYERS.map(([key, label]) => {
        const input = h("input", { type: "checkbox", checked: st.layers.has(key) });
        input.addEventListener("change", () => {
          if (input.checked) st.layers.add(key); else st.layers.delete(key);
          store.set("layers", [...st.layers]);
          renderPins();
        });
        return h("label.layer", { "data-l": key }, input, h("i.sw." + key), h("span", { text: label }), h("span.n.mono", { "data-n": key }));
      }));
    }
    for (const [key] of LAYERS) { const n = box.querySelector(`[data-n=${key}]`); if (n) n.textContent = c[key] || ""; }

    // follow picker
    const fp = $("mapFollow");
    const bots = (st.known && st.known.bots || []).map((b) => b.name);
    const fkey = bots.join("|") + "|" + st.follow;
    if (fp.dataset.key !== fkey) {
      fp.dataset.key = fkey;
      fp.replaceChildren(h("option", { value: "", text: "Follow nobody" }), ...bots.map((b) => h("option", { value: b, text: "Follow " + b, selected: b === st.follow })));
    }

    // markers
    const fbox = $("mapKinds");
    if (!fbox.children.length) {
      fbox.replaceChildren(...[["all", "All"], ...Object.entries(KINDS).map(([k, v]) => [k, v.label])].map(([k, label]) =>
        h("button" + (st.filter === k ? ".on" : ""), { type: "button", "data-f": k, style: KINDS[k] ? `--c:${KINDS[k].color}` : null, onclick: () => {
          st.filter = k;
          fbox.querySelectorAll("button").forEach((b) => b.classList.toggle("on", b.dataset.f === k));
          renderSide();
        } }, KINDS[k] ? h("i.sw", { style: `background:${KINDS[k].color}` }) : null, label)));
    }
    const q = st.search.trim().toLowerCase();
    const list = st.markers
      .filter((m) => st.filter === "all" || m.kind === st.filter)
      .filter((m) => !q || (m.label + " " + m.note + " " + m.kind).toLowerCase().includes(q))
      .sort((a, b) => b.updatedMs - a.updatedMs);
    $("mapMarkCount").textContent = st.markers.length ? String(st.markers.length) : "";
    const rows = $("mapMarkList");
    const sig = JSON.stringify(list.map((m) => [m.id, m.kind, m.label, m.x, m.z, m.y]));
    if (rows.dataset.sig !== sig) {
      rows.dataset.sig = sig;
      rows.replaceChildren(...list.map((m) => {
        const k = kindOf(m.kind);
        return h("button.mrow", { type: "button", style: `--c:${k.color}`, onclick: () => { flyTo(m.x + 0.5, m.z + 0.5, Math.max(st.view.k, 2)); setTimeout(() => openEditor(m), 400); } },
          h("span.head", { html: k.icon }),
          h("span.mtext", {}, h("b", { text: m.label || k.label }), m.note ? h("small", { text: m.note }) : null),
          h("span.mono.mxyz", { text: `${m.x} ${m.y ?? "~"} ${m.z}` }));
      }));
    }
    $("mapMarkEmpty").hidden = list.length > 0;
    $("mapMarkEmpty").textContent = st.markers.length ? "No markers match." : "No markers yet. Right click the map, or press Mark, to put one down.";
  }

  function setDim(dim) {
    if (dim === st.dim) return;
    closePop();
    st.dim = dim;
    store.set("dim", dim);
    resetMap();
  }

  function setServer(s) {
    if (s === st.server) return;
    closePop();
    st.server = s;
    store.set("server", s);
    resetMap();
  }

  function resetMap() {
    st.regions.clear();
    st.known = null;
    st.markers = [];
    st.placed = false;
    st.index = null;
    $("mapDims").dataset.key = "";
    for (const el of st.pinEls.values()) el.remove();
    st.pinEls.clear();
    draw();
    pollIndex();
    pollKnown();
    loadMarkers();
  }

  function setMarking(on) {
    st.marking = on;
    $("mapMark").classList.toggle("on", on);
    stage.classList.toggle("placing", on);
    $("mapHint").hidden = !on;
  }

  function setFollow(name) {
    st.follow = name;
    $("mapFollow").value = name;
    $("mapFollow").dataset.key = "";
    if (name) {
      const b = st.known && (st.known.bots || []).find((x) => x.name === name);
      if (b) flyTo(b.x, b.z, Math.max(st.view.k, 2));
    }
  }

  // ---------------------------------------------------------------- input

  const pointers = new Map();
  let drag = null, pinch = null, pressTimer = 0;

  stage.addEventListener("pointerdown", (ev) => {
    if (ev.target.closest(".mappop, .mapbar, .mapzoom, .pin")) return;
    stage.setPointerCapture(ev.pointerId);
    pointers.set(ev.pointerId, { x: ev.clientX, y: ev.clientY });
    if (pointers.size === 2) {
      const [a, b] = [...pointers.values()];
      pinch = { d: Math.hypot(a.x - b.x, a.y - b.y), k: st.view.k };
      drag = null;
      clearTimeout(pressTimer);
      return;
    }
    drag = { x: ev.clientX, y: ev.clientY, vx: st.view.x, vz: st.view.z, moved: false };
    // a long press on a touch screen is the right click
    if (ev.pointerType === "touch") pressTimer = setTimeout(() => { if (drag && !drag.moved) { drag = null; markAt(ev.clientX, ev.clientY); } }, 550);
  });

  stage.addEventListener("pointermove", (ev) => {
    const r = stage.getBoundingClientRect();
    const [wx, wz] = toWorld(ev.clientX - r.left, ev.clientY - r.top);
    $("mapRead").textContent = `X ${Math.floor(wx)}  Z ${Math.floor(wz)}  ·  chunk ${Math.floor(wx / 16)} ${Math.floor(wz / 16)}`;
    if (!pointers.has(ev.pointerId)) return;
    pointers.set(ev.pointerId, { x: ev.clientX, y: ev.clientY });
    if (pinch && pointers.size === 2) {
      const [a, b] = [...pointers.values()];
      zoomAt((a.x + b.x) / 2 - r.left, (a.y + b.y) / 2 - r.top, pinch.k * Math.hypot(a.x - b.x, a.y - b.y) / pinch.d);
      return;
    }
    if (!drag) return;
    const dx = ev.clientX - drag.x, dy = ev.clientY - drag.y;
    if (!drag.moved && Math.hypot(dx, dy) < 4) return;
    if (!drag.moved) { drag.moved = true; clearTimeout(pressTimer); stage.classList.add("grabbing"); if (st.follow) setFollow(""); }
    st.flying = null;
    st.view.x = drag.vx - dx / st.view.k;
    st.view.z = drag.vz - dy / st.view.k;
    viewChanged();
  });

  const end = (ev) => {
    clearTimeout(pressTimer);
    pointers.delete(ev.pointerId);
    if (pointers.size < 2) pinch = null;
    stage.classList.remove("grabbing");
    if (drag && !drag.moved && ev.type === "pointerup" && !ev.target.closest(".mappop, .mapbar, .mapzoom, .pin")) {
      if (st.marking) markAt(ev.clientX, ev.clientY);
      else if (!pop.hidden) closePop();
    }
    drag = null;
  };
  stage.addEventListener("pointerup", end);
  stage.addEventListener("pointercancel", end);
  stage.addEventListener("pointerleave", () => { if (!pointers.size) $("mapRead").textContent = ""; });

  stage.addEventListener("wheel", (ev) => {
    if (ev.target.closest(".mappop, .mapside")) return;
    ev.preventDefault();
    st.flying = null;
    const r = stage.getBoundingClientRect();
    const dy = ev.deltaMode === 1 ? ev.deltaY * 16 : ev.deltaY;
    zoomAt(ev.clientX - r.left, ev.clientY - r.top, st.view.k * Math.exp(-dy * 0.0016));
  }, { passive: false });

  stage.addEventListener("dblclick", (ev) => {
    if (ev.target.closest(".mappop, .mapbar, .mapzoom, .pin")) return;
    const r = stage.getBoundingClientRect();
    const [wx, wz] = toWorld(ev.clientX - r.left, ev.clientY - r.top);
    flyTo(wx, wz, st.view.k * (ev.shiftKey ? 0.5 : 2), 260);
  });

  stage.addEventListener("contextmenu", (ev) => {
    if (ev.target.closest(".mappop, .mapbar, .mapzoom")) return;
    ev.preventDefault();
    markAt(ev.clientX, ev.clientY);
  });

  function markAt(cx, cy) {
    const r = stage.getBoundingClientRect();
    const [wx, wz] = toWorld(cx - r.left, cy - r.top);
    openEditor({ x: Math.floor(wx), y: null, z: Math.floor(wz), kind: "finding", label: "", note: "" });
  }

  $("mapZoomIn").addEventListener("click", () => zoomAt(st.w / 2, st.h / 2, st.view.k * 2));
  $("mapZoomOut").addEventListener("click", () => zoomAt(st.w / 2, st.h / 2, st.view.k / 2));
  $("mapFit").addEventListener("click", () => centreOnContent(true));
  $("mapMark").addEventListener("click", () => { closePop(); setMarking(!st.marking); });
  $("mapServer").addEventListener("change", (ev) => setServer(ev.target.value));
  $("mapFollow").addEventListener("change", (ev) => setFollow(ev.target.value));
  $("mapSearch").addEventListener("input", (ev) => { st.search = ev.target.value; renderSide(); });
  $("mapGo").addEventListener("submit", (ev) => {
    ev.preventDefault();
    const nums = $("mapGoTo").value.match(/-?\d+(\.\d+)?/g);
    if (!nums || nums.length < 2) { toast("Type coordinates: X Z, or X Y Z", true); return; }
    const [x, z] = nums.length >= 3 ? [+nums[0], +nums[2]] : [+nums[0], +nums[1]];
    setFollow("");
    flyTo(x, z, Math.max(st.view.k, 2));
  });

  window.addEventListener("keydown", (ev) => {
    if (!st.active || ev.target.closest("input, textarea, select")) return;
    if (ev.key === "Escape") { closePop(); setMarking(false); }
    else if (ev.key === "m" || ev.key === "M") { closePop(); setMarking(!st.marking); }
    else if (ev.key === "f" || ev.key === "F") centreOnContent(true);
    else if (ev.key === "+" || ev.key === "=") zoomAt(st.w / 2, st.h / 2, st.view.k * 2);
    else if (ev.key === "-") zoomAt(st.w / 2, st.h / 2, st.view.k / 2);
  });

  if (window.ResizeObserver) new ResizeObserver(resize).observe(stage);
  else window.addEventListener("resize", resize);

  return {
    setActive(on) {
      if (on === st.active) return;
      st.active = on;
      if (on) {
        resize();
        pollIndex();
        pollKnown();
        loadMarkers();
      }
    },
  };
}
