// tobenate: one page. Fleet (fleet.js) runs and commands the bots; Map (map.js) is what they have explored; Plan and World show one bot: polls
// /api/state, draws the plan sheet (zoom, pan, fold), the world view, vitals, inventory, the radar and the log. every
// minecraft picture is the game's own texture (web/mc/).
import { load, texUrl, itemIcon, mobIcon } from "./mc.js";
import { createFleet } from "./fleet.js";
import { createServer } from "./server.js";
import { createMap } from "./map.js";

const $ = (id) => document.getElementById(id);

// the bot the Plan and World tabs show: from the address (/b/<bot>/plan, /b/<bot>/world/eyes), else the last one
// looked at. another bot is another page load (its plan, blocks and log start clean)
const addr = location.pathname.match(/^\/b\/([^/]+)/);
const remembered = (() => { try { return localStorage.getItem("tobenate.bot") || ""; } catch { return ""; } })();
const BOT = addr ? decodeURIComponent(addr[1]) : remembered;
const PREFIX = BOT ? "/b/" + encodeURIComponent(BOT) : "";
const QS = "bot=" + encodeURIComponent(BOT);
if (addr) { try { localStorage.setItem("tobenate.bot", BOT); } catch { /* private window */ } }
const NS = "http://www.w3.org/2000/svg";
const NODE_W = 248, NODE_H = 64, GAP_X = 64, GAP_Y = 12;

const state = {
  data: null,
  tab: null,
  view: { x: 48, y: 48, k: 0.9 },
  follow: true,
  lastUserMove: 0,
  collapsed: new Set(),
  autoCollapsed: new Set(),
  layout: new Map(),
  els: new Map(),
  activeId: null,
  logFilter: "all",
  lastLogSeq: 0,
  fitted: false,
  world: null,
};

// ---------------------------------------------------------------- polling

async function poll() {
  // (only while a bot tab is open: the bot takes its snapshots while someone watches)
  if (BOT && state.tab !== "fleet") {
    try {
      const r = await fetch("/api/state?" + QS, { cache: "no-store" });
      const d = await r.json();
      setConn(d.online, d.why);
      if (d.online) { state.data = d; render(d); }
    } catch {
      setConn(false, "dashboard unreachable");
    }
  }
  setTimeout(poll, ["localhost", "127.0.0.1"].includes(location.hostname) ? 400 : 800);
}

async function pollBlocks() {
  if (state.tab === "world" && state.world) {
    try {
      // the page says which version it has; an unchanged box comes back as a few bytes
      const d = await (await fetch("/api/blocks?" + QS + "&v=" + (state.world.version || 0), { cache: "no-store" })).json();
      if (d.ready) { await state.world.setBlocks(d); $("worldMsg").hidden = true; }
    } catch (e) {
      // say what went wrong instead of "Loading blocks" forever
      $("worldMsg").hidden = false;
      $("worldMsg").textContent = "Could not draw the blocks: " + (e && e.message ? e.message : e);
      console.error(e);
    }
  }
  setTimeout(pollBlocks, 500);
}

function setConn(on, why) {
  if (state.tab === "fleet") return;   // (the fleet tab shows the manager's own status)
  const c = $("conn");
  c.className = "status " + (on ? "on" : "off");
  c.lastElementChild.textContent = on ? "Live" : (why ? "Offline, " + why : "Offline");
}

// ---------------------------------------------------------------- header, vitals, position

function render(d) {
  $("dim").textContent = { overworld: "Overworld", the_nether: "The Nether", the_end: "The End" }[d.dimension] || d.dimension;
  $("clock").textContent = `${d.night ? "Night" : "Day"} ${timeOfDay(d.dayTime)}`;
  setRolling($("doing"), d.dead ? "Dead, waiting to respawn" : capital(d.doing));

  if (state.lastHp != null && d.health < state.lastHp - 0.4) {
    const h = $("hud");
    h.classList.remove("hurt"); void h.offsetWidth; h.classList.add("hurt");
  }
  state.lastHp = d.health;
  hud("hearts", d.health, "heart/full", "heart/half", "heart/container");
  hud("food", d.food, "food_full", "food_half", "food_empty");
  hud("armor", d.armor, "armor_full", "armor_half", "armor_empty");
  $("hpText").textContent = `${fmt1(d.health)}/20`;
  $("foodText").textContent = `${d.food}/20`;
  $("armorText").textContent = `${d.armor}`;
  $("airRow").hidden = d.air >= 300;
  if (d.air < 300) { hud("air", Math.ceil(d.air / 15), "air", "air", "air_empty"); $("airText").textContent = `${Math.round(d.air / 20)}s`; }
  renderEffects(d.effects);

  $("pos").textContent = `${fmt1(d.pos.x)}, ${fmt1(d.pos.y)}, ${fmt1(d.pos.z)}`;
  $("facing").textContent = facing(d.yaw);
  $("light").textContent = `Sky ${d.light.sky}, block ${d.light.block}` + (d.light.spawnable ? ", mobs can spawn" : "");
  setFlash($("nav"), d.nav || "–");
  setFlash($("reflex"), d.survival ? capital(d.survival) : "–");
  setFlash($("detour"), d.detour ? capital(d.detour) : "–");

  renderInventory(d);
  renderStats(d);
  renderNearby(d);
  renderLog(d);
  renderGraph(d.graph);
  if (state.world) state.world.setState(d);
}

const fmt1 = (n) => Number(n).toFixed(1);

/** replaces a line of text with a short roll-in when it changes. */
function setRolling(el, text) {
  if (el.textContent === text) return;
  el.textContent = text;
  el.classList.remove("roll"); void el.offsetWidth; el.classList.add("roll");
}
/** a value that briefly lights up in the accent when it changes. */
function setFlash(el, text) {
  if (el.textContent === text) return;
  el.textContent = text;
  if (text !== "–") { el.classList.add("flash"); setTimeout(() => el.classList.remove("flash"), 900); }
}
const capital = (s) => (s ? s[0].toUpperCase() + s.slice(1) : s);
function timeOfDay(t) {
  const h = Math.floor((t / 1000 + 6) % 24), m = Math.floor(((t % 1000) / 1000) * 60);
  return `${String(h).padStart(2, "0")}:${String(m).padStart(2, "0")}`;
}
function facing(yaw) {
  const dirs = ["South", "South-west", "West", "North-west", "North", "North-east", "East", "South-east"];
  const y = ((yaw % 360) + 360) % 360;
  return `${dirs[Math.round(y / 45) % 8]}, ${Math.round(y)}°`;
}

/** ten HUD icons for a value out of 20, like the game: full, half, empty. */
const hudCache = new Map();
function hud(id, value, full, half, empty) {
  const key = `${Math.round(value)}`;
  if (hudCache.get(id) === key) return;
  hudCache.set(id, key);
  const v = Math.max(0, Math.round(value));
  const before = state.hudBefore?.[id];
  state.hudBefore = { ...(state.hudBefore || {}), [id]: v };
  let html = "";
  for (let i = 0; i < 10; i++) {
    const n = v - i * 2;
    const top = n >= 2 ? full : n === 1 ? half : null;
    // an icon that just emptied blinks, like the game's
    const lost = before != null && before > v && before > i * 2 && v < i * 2 + 2;
    html += `<span${lost ? ' class="lost"' : ""}><img src="${texUrl("gui/sprites/hud/" + empty)}" alt="">${top ? `<img src="${texUrl("gui/sprites/hud/" + top)}" alt="">` : ""}</span>`;
  }
  $(id).innerHTML = html;
}

function renderEffects(effects) {
  $("effects").innerHTML = effects.map((e) =>
    `<span class="effect"><img src="${texUrl("mob_effect/" + e.name)}" alt="">${capital(e.name.replace(/_/g, " "))} ${roman(e.level)}, ${e.ticks < 0 ? "∞" : Math.round(e.ticks / 20) + "s"}</span>`).join("");
}
const roman = (n) => ["", "I", "II", "III", "IV", "V"][n] || n;

// ---------------------------------------------------------------- inventory

const OUTLINES = ["helmet", "chestplate", "leggings", "boots"];
const slotSig = new Map(), slotPrev = new Map();
async function slotsInto(el, slots, opts = {}) {
  const sig = JSON.stringify(slots) + (opts.sel ?? "");
  if (slotSig.get(el.id) === sig) return;
  slotSig.set(el.id, sig);
  const prev = slotPrev.get(el.id) || [];
  slotPrev.set(el.id, slots.map((s) => (s.name ? s.name + ":" + s.count : "")));
  const parts = await Promise.all(slots.map(async (s, i) => {
    // a slot that got something new (not just a different count) pops in
    const changed = prev.length > 0 && s.name && !(prev[i] || "").startsWith(s.name + ":");
    const sel = (opts.sel === i ? " sel" : "") + (changed ? " pop" : "");
    if (!s.name) {
      const out = opts.outline ? opts.outline[i] : null;
      return `<div class="slot${sel}">${out ? `<img class="outline" src="${texUrl("gui/sprites/container/slot/" + out)}" alt="">` : ""}</div>`;
    }
    const icon = await itemIcon(s.name);
    const name = s.name.replace(/_/g, " ");
    const title = `${capital(name)}${s.count > 1 ? `, ${s.count}` : ""}${s.dur != null ? `, ${Math.round(s.dur * 100)}% durability` : ""}${s.ench ? `, ${s.ench.join(", ")}` : ""}`;
    const dur = s.dur != null && s.dur < 1
      ? `<div class="dur"><i style="width:${s.dur * 100}%;background:hsl(${Math.round(s.dur * 120)} 70% 50%)"></i></div>` : "";
    return `<div class="slot${sel}" title="${escapeHtml(title)}">${icon ? `<img src="${icon}" alt="${escapeHtml(name)}">` : `<span class="mono">${escapeHtml(name.slice(0, 2))}</span>`}` +
      `${s.count > 1 ? `<span class="cnt">${s.count}</span>` : ""}${dur}</div>`;
  }));
  // (the icons are awaited: a newer render may have started meanwhile, and an older one must not land on top of it)
  if (slotSig.get(el.id) !== sig) return;
  el.innerHTML = parts.join("");
}
function renderInventory(d) {
  const inv = d.inventory;
  slotsInto($("armorSlots"), inv.armor, { outline: OUTLINES });
  slotsInto($("offhand"), [inv.offhand], { outline: ["shield"] });
  slotsInto($("mainSlots"), inv.main);
  slotsInto($("hotbar"), inv.hotbar, { sel: d.selected });
  $("invCount").textContent = `${[...inv.main, ...inv.hotbar].filter((s) => s.name).length}/36`;
}

function renderStats(d) {
  const entries = Object.entries(d.stats || {}).filter(([, v]) => v).sort((a, b) => b[1] - a[1]).slice(0, 12);
  $("stats").innerHTML = entries.length
    ? entries.map(([k, v]) => `<dt>${capital(k.replace(/_/g, " "))}</dt><dd>${v.toLocaleString()}</dd>`).join("")
    : `<dt>Nothing yet</dt><dd></dd>`;
}

// ---------------------------------------------------------------- nearby and radar

let nearSig = "";
async function renderNearby(d) {
  $("nearCount").textContent = d.nearby.length ? `${d.nearby.length}` : "";
  radar.target = d;
  const sig = d.nearby.map((e) => `${e.id}:${e.dist}:${e.hp}`).join("|");
  if (sig === nearSig) return;
  nearSig = sig;
  const rows = await Promise.all(d.nearby.map(async (e) => {
    const icon = e.type === "player" ? null : await mobIcon(e.type);
    return `<div class="ent">${icon ? `<img src="${icon}" alt="">` : "<span></span>"}
      <span class="name"><i class="t-${e.threat}"></i>${escapeHtml(e.name || capital(e.type.replace(/_/g, " ")))}</span>
      <span class="h mono">${e.hp != null && e.threat !== "passive" ? `${fmt1(e.hp)} hp` : ""}</span>
      <span class="d mono">${fmt1(e.dist)} m</span></div>`;
  }));
  $("nearby").innerHTML = rows.join("") || `<div class="ent"><span></span><span class="name" style="color:var(--text-3)">Nothing within 48 blocks</span></div>`;
}

const THREAT = { hostile: "#f87171", boss: "#f87171", neutral: "#fb923c", passive: "#4ade80", player: "#60a5fa" };
const radar = { target: null, dots: new Map(), yaw: 0 };

/** the radar, every frame: a sweeping beam, dots gliding to where the mobs are now and lighting up as it passes. */
function radarLoop(t) {
  const cv = $("radar"), g = cv.getContext("2d"), W = cv.width, R = W / 2, range = 48, d = radar.target;
  g.clearRect(0, 0, W, W);
  g.save();
  g.translate(R, R);
  const rr = R - 12;
  g.strokeStyle = "rgba(255,255,255,0.07)";
  g.lineWidth = 2;
  for (const r of [16, 32, 48]) { g.beginPath(); g.arc(0, 0, (r / range) * rr, 0, Math.PI * 2); g.stroke(); }
  g.beginPath(); g.moveTo(-rr, 0); g.lineTo(rr, 0); g.moveTo(0, -rr); g.lineTo(0, rr); g.stroke();
  // the sweep: a fading wedge behind a bright line
  const a = ((t / 1000) * Math.PI * 0.9) % (Math.PI * 2);
  const grad = g.createConicGradient(a - Math.PI * 0.5, 0, 0);
  grad.addColorStop(0, "rgba(220,220,220,0)");
  grad.addColorStop(0.25, "rgba(220,220,220,0.14)");
  grad.addColorStop(0.2501, "rgba(220,220,220,0)");
  grad.addColorStop(1, "rgba(220,220,220,0)");
  g.fillStyle = grad;
  g.beginPath(); g.arc(0, 0, rr, 0, Math.PI * 2); g.fill();
  g.strokeStyle = "rgba(230,230,230,0.6)";
  g.beginPath(); g.moveTo(0, 0); g.lineTo(Math.cos(a) * rr, Math.sin(a) * rr); g.stroke();
  g.fillStyle = "#6a6a6a";
  g.font = "500 18px 'IBM Plex Mono', monospace";
  g.textAlign = "center";
  g.fillText("N", 0, -rr + 22);
  if (d) {
    // the view cone (yaw 0 faces south, +z; 90 faces west, -x)
    const dyaw = ((d.yaw - radar.yaw + 540) % 360) - 180;
    radar.yaw += dyaw * 0.15;
    const yaw = (radar.yaw * Math.PI) / 180, ang = Math.atan2(Math.cos(yaw), -Math.sin(yaw));
    g.fillStyle = "rgba(255,255,255,0.06)";
    g.beginPath(); g.moveTo(0, 0); g.arc(0, 0, rr, ang - 0.45, ang + 0.45); g.closePath(); g.fill();
    const scale = rr / range, seen = new Set();
    for (const e of d.nearby) {
      seen.add(e.id);
      let p = radar.dots.get(e.id);
      if (!p) { p = { x: e.dx, z: e.dz, born: t }; radar.dots.set(e.id, p); }
      p.x += (e.dx - p.x) * 0.15; p.z += (e.dz - p.z) * 0.15;
      const x = p.x * scale, y = p.z * scale;
      if (Math.hypot(x, y) > rr - 4) continue;
      // how long since the beam passed this dot (0 = right now)
      const behind = ((a - Math.atan2(y, x)) % (Math.PI * 2) + Math.PI * 2) % (Math.PI * 2);
      const glow = Math.max(0, 1 - behind / 1.5);
      const size = (e.threat === "boss" ? 8 : 5) * Math.min(1, (t - p.born) / 300) + glow * 2;
      g.fillStyle = THREAT[e.threat] || "#a8a8a8";
      g.globalAlpha = 0.7 + glow * 0.3;
      g.beginPath(); g.arc(x, y, size, 0, Math.PI * 2); g.fill();
      g.globalAlpha = 1;
      if (Math.abs(e.dy) > 3) {
        g.fillStyle = "#6a6a6a";
        g.font = "500 15px 'IBM Plex Mono', monospace";
        g.fillText((e.dy > 0 ? "+" : "") + Math.round(e.dy), x, y - 10);
      }
    }
    for (const id of radar.dots.keys()) if (!seen.has(id)) radar.dots.delete(id);
  }
  g.fillStyle = "#f2f2f2";
  g.beginPath(); g.arc(0, 0, 6, 0, Math.PI * 2); g.fill();
  g.restore();
  requestAnimationFrame(radarLoop);
}
requestAnimationFrame(radarLoop);

// ---------------------------------------------------------------- log

function renderLog(d) {
  const box = $("log");
  const atBottom = box.scrollTop + box.clientHeight >= box.scrollHeight - 24;
  const fresh = d.log.filter((l) => l.seq > state.lastLogSeq);
  if (!fresh.length) return;
  const first = !state.logStarted;
  state.logStarted = true;
  state.lastLogSeq = fresh[fresh.length - 1].seq;
  for (const l of fresh) {
    if (/^\[nav\] (step|  sim|parkour)/.test(l.text)) continue;   // the per-step trace is too much for a page
    const div = document.createElement("div");
    const ai = l.text.startsWith("[ai]");
    div.className = (ai ? "ai " : "") + l.level + (first ? "" : " new");
    div.dataset.level = l.level;
    div.dataset.ai = ai ? "1" : "";
    div.innerHTML = `<span class="tm">${l.time}</span>${escapeHtml(l.text)}`;
    div.hidden = !logVisible(div);
    box.appendChild(div);
  }
  while (box.children.length > 400) box.firstChild.remove();
  if (atBottom) box.scrollTop = box.scrollHeight;
}
function logVisible(div) {
  const f = state.logFilter, lv = div.dataset.level;
  if (f === "all") return true;
  if (f === "ai") return div.dataset.ai === "1";
  if (f === "warn") return lv === "WARN" || lv === "ERROR";
  return lv === f;
}
document.querySelectorAll("#logFilters button").forEach((b) => b.addEventListener("click", () => {
  document.querySelectorAll("#logFilters button").forEach((x) => x.classList.toggle("on", x === b));
  state.logFilter = b.dataset.f;
  for (const div of $("log").children) div.hidden = !logVisible(div);
  $("log").scrollTop = $("log").scrollHeight;
}));
const escapeHtml = (s) => String(s).replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));

// ---------------------------------------------------------------- plan sheet: layout

function renderGraph(g) {
  const byId = new Map(g.nodes.map((n) => [n.id, { ...n, kids: [] }]));
  let root = null;
  for (const n of byId.values()) {
    if (n.parent && byId.has(n.parent)) byId.get(n.parent).kids.push(n);
    else if (!root) root = n;
  }
  if (!root) return;

  // finished steps and plans already in hand start folded, so the sheet stays readable
  for (const n of byId.values()) {
    // (steps not reached yet start folded too: their lists are long and say little until the bot gets there)
    const quiet = n.status === "done" || (n.kind === "milestone" && n.status === "pending");
    if ((n.kind === "plan" || n.kind === "milestone") && quiet && n.kids.length && !state.autoCollapsed.has(n.id)) {
      state.autoCollapsed.add(n.id);
      state.collapsed.add(n.id);
    }
  }

  // a tidy tree, left to right: leaves stacked, each parent centred on its children
  const pos = new Map();
  let cursor = 0;
  (function place(n, depth) {
    const kids = state.collapsed.has(n.id) ? [] : n.kids;
    const x = depth * (NODE_W + GAP_X);
    if (!kids.length) { pos.set(n.id, { x, y: cursor }); cursor += NODE_H + GAP_Y; return; }
    for (const k of kids) place(k, depth + 1);
    const ys = kids.map((k) => pos.get(k.id).y);
    pos.set(n.id, { x, y: (Math.min(...ys) + Math.max(...ys)) / 2 });
    if (n.kind === "goal" || n.kind === "milestone") cursor += GAP_Y;
  })(root, 0);
  state.layout = pos;

  let active = null;
  for (const n of byId.values()) if (n.status === "active" && pos.has(n.id) && (!active || depthOf(n, byId) > depthOf(active, byId))) active = n;
  const activeChanged = active && active.id !== state.activeId;
  state.activeId = active ? active.id : null;
  const hot = new Set();
  for (let n = active; n; n = n.parent ? byId.get(n.parent) : null) hot.add(n.id);

  drawEdges(byId, pos, hot, g.sequence);
  drawNodes(byId, pos);

  if (state.tab !== "plan") return;
  // first look: the active task up close (the whole run is one press of Fit away)
  if (!state.fitted) { if (state.activeId) centreOn(state.activeId, false, 0.9); else fit(false); state.fitted = true; }
  else if (state.follow && activeChanged && Date.now() - state.lastUserMove > 6000) centreOn(state.activeId, true);
}
function depthOf(n, byId) { let d = 0; while (n && n.parent) { n = byId.get(n.parent); d++; } return d; }

// ---------------------------------------------------------------- plan sheet: drawing

function el(tag, attrs, parent) {
  const e = document.createElementNS(NS, tag);
  for (const k in attrs) e.setAttribute(k, attrs[k]);
  if (parent) parent.appendChild(e);
  return e;
}

function drawEdges(byId, pos, hot, sequence) {
  const g = $("edges");
  g.innerHTML = "";
  for (const n of byId.values()) {
    if (!n.parent || !pos.has(n.id) || !pos.has(n.parent)) continue;
    const a = pos.get(n.parent), b = pos.get(n.id);
    const x1 = a.x + NODE_W, y1 = a.y + NODE_H / 2, x2 = b.x, y2 = b.y + NODE_H / 2, mx = (x1 + x2) / 2;
    el("path", { d: `M${x1},${y1} C${mx},${y1} ${mx},${y2} ${x2},${y2}`, class: "edge" + (hot.has(n.id) && hot.has(n.parent) ? " hot" : n.status === "done" ? " done" : "") }, g);
  }
  for (const [from, to] of sequence || []) {
    if (!pos.has(from) || !pos.has(to)) continue;
    const a = pos.get(from), b = pos.get(to), x = a.x + 28;
    el("path", { d: `M${x},${a.y + NODE_H} L${x},${b.y}`, class: "edge seq", "marker-end": "url(#arrow)" }, g);
  }
}

const STATUS_FILL = { done: "#4ade80", active: "#d6d6d6", running: "#a3a3a3", pending: "#3a3a3a", failed: "#f87171", impossible: "#f87171" };
const KIND_LABEL = { goal: "Goal", milestone: "Step", req: "Needs", task: "Task", plan: "Plan", reflex: "Reflex" };
const STATUS_LABEL = { done: "done", active: "active", running: "running", pending: "to do", failed: "failed", impossible: "no way found" };

function drawNodes(byId, pos) {
  const layer = $("nodes");
  const seen = new Set();
  for (const n of byId.values()) {
    if (!pos.has(n.id)) continue;
    seen.add(n.id);
    let g = state.els.get(n.id);
    if (!g) {
      g = el("g", { class: "node" }, layer);
      g.dataset.id = n.id;
      el("rect", { class: "box", width: NODE_W, height: NODE_H, rx: 10 }, g);
      el("rect", { class: "ants", x: 0.75, y: 0.75, width: NODE_W - 1.5, height: NODE_H - 1.5, rx: 10 }, g);
      el("rect", { class: "bar", x: 0, y: 14, width: 3, height: NODE_H - 28, rx: 1.5 }, g);
      el("rect", { class: "iconbg", x: 12, y: 16, width: 32, height: 32, rx: 6 }, g);
      el("image", { class: "icon px", x: 16, y: 20, width: 24, height: 24 }, g);
      el("text", { class: "kind", x: 56, y: 20 }, g);
      el("text", { class: "label", x: 56, y: 38 }, g);
      el("text", { class: "sub", x: 56, y: 54 }, g);
      const fold = el("g", { class: "foldg" }, g);
      el("rect", { class: "fold", x: NODE_W - 40, y: 20, width: 28, height: 24, rx: 6 }, fold);
      el("text", { class: "foldtxt", x: NODE_W - 26, y: 36, "text-anchor": "middle" }, fold);
      g.addEventListener("click", (ev) => { ev.stopPropagation(); toggle(g.dataset.id); });
      g.addEventListener("dblclick", (ev) => { ev.stopPropagation(); centreOn(g.dataset.id, true); });
      g.addEventListener("mousemove", (ev) => showTip(ev, g.dataset.id));
      g.addEventListener("mouseleave", hideTip);
      g.style.opacity = 0;
      requestAnimationFrame(() => (g.style.opacity = ""));
      state.els.set(n.id, g);
    }
    const p = pos.get(n.id);
    g.style.transform = `translate(${p.x}px, ${p.y}px)`;
    g.setAttribute("class", `node ${n.status}`);
    g.querySelector(".bar").setAttribute("fill", STATUS_FILL[n.status] || "#3f3f3f");
    g._data = n;
    const [kindT, labelT, subT] = g.querySelectorAll("text");
    kindT.textContent = KIND_LABEL[n.kind] || n.kind;
    labelT.textContent = clip(capital(n.label), 24);
    subT.textContent = clip(n.sub || "", 30);
    setIcon(g, n);
    const fold = g.querySelector(".foldg");
    fold.style.display = n.kids.length ? "" : "none";
    g.querySelector(".foldtxt").textContent = state.collapsed.has(n.id) ? countDesc(n) : "–";
  }
  for (const [id, g] of state.els) if (!seen.has(id)) { g.remove(); state.els.delete(id); }
}

/** the node's picture: the item it is about, else the block for the task. */
function setIcon(g, n) {
  const want = n.item || null;
  if (g._icon === want) return;
  g._icon = want;
  const image = g.querySelector(".icon"), bg = g.querySelector(".iconbg");
  const show = (url) => {
    image.style.display = url ? "" : "none";
    bg.style.display = url ? "" : "none";
    if (url) image.setAttribute("href", url);
    const x = url ? 56 : 16;
    for (const t of g.querySelectorAll("text:not(.foldtxt)")) t.setAttribute("x", x);
  };
  show(null);
  if (want) itemIcon(want).then((url) => { if (g._icon === want) show(url); });
}
const clip = (s, n) => (s.length > n ? s.slice(0, n - 1) + "…" : s);
function countDesc(n) { let c = 0; for (const k of n.kids) c += 1 + countDesc(k); return c; }

function toggle(id) {
  if (state.collapsed.has(id)) state.collapsed.delete(id); else state.collapsed.add(id);
  state.autoCollapsed.add(id);
  if (state.data) renderGraph(state.data.graph);
}

function showTip(ev, id) {
  const g = state.els.get(id), n = g && g._data;
  if (!n) return;
  const tip = $("tip");
  tip.innerHTML = `<b>${escapeHtml(capital(n.label))}</b><div class="t-sub">${escapeHtml(n.sub || "")}</div>` +
    `<div class="t-sub">${KIND_LABEL[n.kind] || n.kind}, ${STATUS_LABEL[n.status] || n.status}${n.kids.length ? `, ${n.kids.length} below` : ""}</div>` +
    (n.detail ? `<div class="t-det">${escapeHtml(capital(n.detail))}</div>` : "");
  const box = $("graph").getBoundingClientRect();
  tip.hidden = false;
  tip.style.left = Math.min(ev.clientX - box.left + 16, box.width - 376) + "px";
  tip.style.top = (ev.clientY - box.top + 16) + "px";
}
function hideTip() { $("tip").hidden = true; }

// ---------------------------------------------------------------- plan sheet: zoom and pan

const svg = $("graph"), vp = $("viewport");
function applyView(animate) {
  const { x, y, k } = state.view;
  vp.style.transition = animate ? "transform .4s cubic-bezier(0.2, 0.7, 0.2, 1)" : "none";
  vp.style.transform = `translate(${x}px, ${y}px) scale(${k})`;
  $("zoom").textContent = Math.round(k * 100) + "%";
}
svg.addEventListener("wheel", (ev) => {
  ev.preventDefault();
  const r = svg.getBoundingClientRect(), mx = ev.clientX - r.left, my = ev.clientY - r.top;
  const k0 = state.view.k, k = Math.min(3, Math.max(0.12, k0 * Math.exp(-ev.deltaY * 0.0015)));
  state.view.x = mx - ((mx - state.view.x) * k) / k0;
  state.view.y = my - ((my - state.view.y) * k) / k0;
  state.view.k = k;
  state.lastUserMove = Date.now();
  applyView(false);
}, { passive: false });

let drag = null;
svg.addEventListener("pointerdown", (ev) => {
  if (ev.target.closest(".node")) return;
  drag = { x: ev.clientX, y: ev.clientY, vx: state.view.x, vy: state.view.y };
  svg.setPointerCapture(ev.pointerId);
  svg.classList.add("panning");
});
svg.addEventListener("pointermove", (ev) => {
  if (!drag) return;
  state.view.x = drag.vx + ev.clientX - drag.x;
  state.view.y = drag.vy + ev.clientY - drag.y;
  state.lastUserMove = Date.now();
  applyView(false);
});
const endDrag = () => { drag = null; svg.classList.remove("panning"); };
svg.addEventListener("pointerup", endDrag);
svg.addEventListener("pointercancel", endDrag);

function fit(animate = true) {
  if (!state.layout.size) return;
  let x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity;
  for (const p of state.layout.values()) {
    x0 = Math.min(x0, p.x); y0 = Math.min(y0, p.y); x1 = Math.max(x1, p.x + NODE_W); y1 = Math.max(y1, p.y + NODE_H);
  }
  const r = svg.getBoundingClientRect(), pad = 48;
  const k = Math.min(1.2, Math.max(0.12, Math.min((r.width - pad * 2) / (x1 - x0), (r.height - pad * 2) / (y1 - y0))));
  state.view = { k, x: (r.width - (x1 - x0) * k) / 2 - x0 * k, y: (r.height - (y1 - y0) * k) / 2 - y0 * k };
  applyView(animate);
}
function centreOn(id, animate, zoom) {
  const p = state.layout.get(id);
  if (!p) return;
  const r = svg.getBoundingClientRect(), k = zoom || Math.min(1.4, Math.max(state.view.k, 1));
  state.view = { k, x: r.width * 0.6 - (p.x + NODE_W / 2) * k, y: r.height / 2 - (p.y + NODE_H / 2) * k };
  applyView(animate);
}

$("fit").addEventListener("click", () => { state.lastUserMove = Date.now(); fit(); });
$("follow").addEventListener("click", () => {
  state.follow = !state.follow;
  $("follow").classList.toggle("on", state.follow);
  if (state.follow && state.activeId) { state.lastUserMove = 0; centreOn(state.activeId, true); }
});
$("expand").addEventListener("click", () => {
  state.collapsed.clear();
  if (state.data) { for (const n of state.data.graph.nodes) state.autoCollapsed.add(n.id); renderGraph(state.data.graph); }
});
$("collapse").addEventListener("click", () => {
  if (!state.data) return;
  const parents = new Set(state.data.graph.nodes.map((n) => n.parent));
  for (const n of state.data.graph.nodes)
    if ((n.kind === "plan" || (n.kind === "milestone" && n.status !== "active")) && parents.has(n.id)) state.collapsed.add(n.id);
  renderGraph(state.data.graph);
});

// ---------------------------------------------------------------- the tabs and the address
// /fleet (and /) is the fleet tab; a bot's tabs are /b/<bot>/plan, /b/<bot>/world/eyes, /b/<bot>/world/orbit

const ROUTES = {
  "/plan": { tab: "plan", trail: [["Plan", "/plan"]] },
  "/world/eyes": { tab: "world", cam: "eyes", trail: [["World", "/world/eyes"], ["Eyes", "/world/eyes"]] },
  "/world/orbit": { tab: "world", cam: "orbit", trail: [["World", "/world/eyes"], ["Orbit", "/world/orbit"]] },
};
const ALIASES = { "/": "/plan", "/world": "/world/eyes" };

/** goes to an address (or the one in the bar when none is given) and shows what it names. */
function route(path, push) {
  path = (path || location.pathname).replace(/\/+$/, "") || "/";
  const go = (full) => {
    if (push && full !== location.pathname) history.pushState(null, "", full);
    else if (full !== location.pathname) history.replaceState(null, "", full);
  };
  if (path === "/" || path === "/fleet") {
    go("/fleet");
    document.title = "tobenate · fleet";
    setTab("fleet");
    return;
  }
  if (path === "/map") {
    go("/map");
    document.title = "tobenate · map";
    setTab("map");
    return;
  }
  if (path === "/server") {
    go("/server");
    document.title = "tobenate · server";
    setTab("server");
    return;
  }
  const m = path.match(/^\/b\/([^/]+)(\/.*)?$/);
  if (m) {
    // another bot: a fresh page for it (its plan, world and log start clean)
    if (decodeURIComponent(m[1]) !== BOT) { location.href = path; return; }
    path = m[2] || "/plan";
  }
  if (!BOT) {
    go("/fleet");
    setTab("nobot");
    return;
  }
  path = ALIASES[path] || (ROUTES[path] ? path : "/plan");
  go(PREFIX + path);
  const r = ROUTES[path];
  document.title = `${BOT} · ${r.trail.map((t) => t[0]).join(" · ")}`;
  const crumbs = $("crumbs");
  crumbs.replaceChildren();
  const link = (text, href, here) => Object.assign(document.createElement("a"), { textContent: text, href, className: here ? "here" : "" });
  const sep = () => Object.assign(document.createElement("i"), { textContent: "/" });
  crumbs.append(link("fleet", "/fleet"), sep(), link(BOT, PREFIX + "/plan"));
  r.trail.forEach(([name, href], i) => crumbs.append(sep(), link(name, PREFIX + href, i === r.trail.length - 1)));
  setTab(r.tab).then(() => { if (r.cam) setCam(r.cam); });
}

// every link inside the page goes through the router (no reloads)
document.addEventListener("click", (ev) => {
  const a = ev.target.closest("a[href^='/']");
  if (!a || a.hasAttribute("data-hard") || ev.ctrlKey || ev.metaKey || ev.shiftKey || ev.button !== 0) return;
  ev.preventDefault();
  route(a.getAttribute("href"), true);
});
window.addEventListener("popstate", () => route());

async function setTab(tab) {
  const changed = state.tab !== tab;
  state.tab = tab;
  // (the fleet and server tabs need no bot: the header drops the bot's bits for both)
  const fleetTab = tab === "fleet" || tab === "server" || tab === "map";
  document.body.classList.toggle("on-fleet", fleetTab);
  document.querySelector("[data-screen=fleet]").hidden = tab !== "fleet";
  document.querySelector("[data-screen=server]").hidden = tab !== "server";
  document.querySelector("[data-screen=map]").hidden = tab !== "map";
  document.querySelector("[data-screen=bot]").hidden = fleetTab;
  document.querySelector("[data-screen=bot]").classList.toggle("nobot", tab === "nobot");
  fleet.setActive(tab === "fleet");
  server.setActive(tab === "server");
  map.setActive(tab === "map");
  document.querySelectorAll("[data-tab]").forEach((b) => b.classList.toggle("on", b.dataset.tab === tab));
  moveInk();
  if (fleetTab || tab === "nobot") {
    if (state.world) state.world.setActive(false);
    live(false);
    document.querySelectorAll("[data-view]").forEach((v) => (v.hidden = v.dataset.view !== "nobot"));
    document.querySelectorAll("[data-for]").forEach((v) => (v.hidden = true));
    $("crumbs").hidden = true;
    if (fleetTab) setFleetConn(fleetOk);
    return;
  }
  $("crumbs").hidden = false;
  document.querySelectorAll("[data-view]").forEach((v) => {
    v.hidden = v.dataset.view !== tab;
    if (!v.hidden && changed) { v.classList.remove("in"); void v.offsetWidth; v.classList.add("in"); }
  });
  document.querySelectorAll("[data-for]").forEach((v) => (v.hidden = v.dataset.for !== tab));
  if (tab === "world" && !state.world) {
    try {
      const { WorldView } = await import("./view3d.js");
      state.world = new WorldView($("world"), (info) => ($("worldInfo").textContent = info));
      if (state.data) state.world.setState(state.data);
    } catch (e) {
      $("worldMsg").textContent = "The 3D view could not start: " + e.message;
    }
  }
  if (state.world) state.world.setActive(tab === "world");
  live(tab === "world");
  if (tab === "plan" && state.activeId && state.follow && changed) centreOn(state.activeId, false);
}

function setCam(cam) {
  document.querySelectorAll("[data-cam]").forEach((x) => x.classList.toggle("on", x.dataset.cam === cam));
  if (state.world) state.world.setMode(cam);
}

/** the bot's movement every tick while the World view is open (server-sent events), closed otherwise. */
let liveSource = null;
function live(on) {
  if (on && !liveSource) {
    liveSource = new EventSource("/api/live?" + QS);
    liveSource.onmessage = (ev) => {
      let d;
      try { d = JSON.parse(ev.data); } catch { return; }   // (one bad line must not stop the view)
      if (state.world) state.world.pushLive(d);
    };
  } else if (!on && liveSource) {
    liveSource.close();
    liveSource = null;
  }
}

$("full").addEventListener("click", () => {
  if (document.fullscreenElement) document.exitFullscreen();
  else $("stage").requestFullscreen();
});
document.addEventListener("fullscreenchange", () => {
  $("full").textContent = document.fullscreenElement ? "Exit fullscreen" : "Fullscreen";
  if (state.world) state.world.resize();
});

window.addEventListener("keydown", (ev) => {
  if (ev.target.closest("input, textarea, select")) return;
  if (state.tab === "plan" && (ev.key === "f" || ev.key === "F")) fit();
  if (state.tab === "plan" && (ev.key === "a" || ev.key === "A")) $("follow").click();
});

/** the pill behind the current tab glides to it (measured on screen: the badge and dots change the tabs' widths). */
function moveInk() {
  const b = document.querySelector(".nav a.on"), ink = $("navInk"), nav = ink.parentElement;
  if (!b) { ink.style.opacity = "0"; ink.style.width = "0"; return; }
  const r = b.getBoundingClientRect(), n = nav.getBoundingClientRect();
  ink.style.opacity = "1";
  ink.style.width = r.width + "px";
  ink.style.transform = `translateX(${r.left - n.left - nav.clientLeft}px)`;
}
window.addEventListener("resize", moveInk);
// (a tab growing, the fleet badge "9/10" -> "10/10" say, moves every tab after it)
if (window.ResizeObserver) { const ro = new ResizeObserver(() => moveInk()); document.querySelectorAll(".nav a").forEach((a) => ro.observe(a)); }
if (document.fonts) document.fonts.ready.then(moveInk);

// ---------------------------------------------------------------- the fleet tab, the bot picker, toasts

function toast(text, err) {
  const t = document.createElement("div");
  t.className = "toast" + (err ? " err" : "");
  t.textContent = text;
  $("toasts").append(t);
  setTimeout(() => t.remove(), err ? 6000 : 3000);
}

let fleetOk = false;
function setFleetConn(ok) {
  const c = $("conn");
  c.className = "status " + (ok ? "on" : "off");
  c.lastElementChild.textContent = ok ? "Live" : "Manager unreachable";
}

/** the bot picker and the fleet badge, from every fleet poll (also while a bot tab is open). */
function onFleet(d, ok) {
  fleetOk = ok;
  if (state.tab === "fleet" || state.tab === "server" || state.tab === "map") setFleetConn(ok);
  if (!d) return;
  const online = d.bots.filter((b) => b.state === "online").length;
  $("fleetBadge").hidden = !d.bots.length;
  $("fleetBadge").textContent = `${online}/${d.bots.length}`;
  const pick = $("botPick");
  const key = d.bots.map((b) => b.name).join("|") + "|" + BOT;
  if (pick.dataset.key !== key) {
    pick.dataset.key = key;
    const opts = d.bots.map((b) => Object.assign(document.createElement("option"), { value: b.name, textContent: b.name, selected: b.name === BOT }));
    if (!BOT || !d.bots.some((b) => b.name === BOT)) opts.unshift(Object.assign(document.createElement("option"), { value: "", textContent: BOT || "Pick a bot", selected: true }));
    pick.replaceChildren(...opts);
  }
  const me = d.bots.find((b) => b.name === BOT);
  $("botDot").className = "dot " + (me ? (me.info && me.info.dead ? "dead" : me.state) : "");
}

$("botPick").addEventListener("change", (ev) => {
  const name = ev.target.value;
  if (!name || name === BOT) return;
  const rest = state.tab === "world" ? "/world/eyes" : "/plan";
  location.href = "/b/" + encodeURIComponent(name) + rest;
});

// the bot tabs' links are below the bot's address; with no bot yet they lead to the "pick a bot" note
document.querySelectorAll(".nav a[data-bot], .seg a").forEach((a) => {
  if (BOT) a.setAttribute("href", PREFIX + a.getAttribute("href"));
  else if (a.matches(".nav a")) a.title = "Open a bot from the fleet first";
});

const fleet = createFleet({ onData: onFleet, toast });
// the server tab; its state also lights the dot on the tab
const server = createServer({
  toast,
  onStatus: (d) => {
    const cls = !d ? "" : d.state === "running" ? "on" : d.state === "stopped" || d.state === "missing" ? "off" : "busy";
    $("serverDot").className = "sdot " + cls;
    $("serverDot").title = d ? d.state : "";
  },
});
const map = createMap({ toast });
window.__tobenate = state;   // for poking at the page from the devtools console
applyView(false);
load().catch(() => {});
route();
poll();
pollBlocks();
