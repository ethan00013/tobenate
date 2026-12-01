// tobenate fleet tab: polls /api/fleet, keeps a row per bot, the hunt (targets, how the fleet split itself over them,
// which squads are going in) and the events; orders go to the selected bots, or all of them. every name on the page
// is set as text (player and item names come from the server and could hold anything).
const $ = (id) => document.getElementById(id);

/** a small element helper: h("div.a.b", { title: "x" }, child, "text"). */
function h(sel, attrs, ...kids) {
  const [tag, ...cls] = sel.split(".");
  const el = document.createElement(tag || "div");
  if (cls.length) el.className = cls.join(" ");
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v == null || v === false) continue;
    if (k === "text") el.textContent = v;
    else if (k.startsWith("on")) el.addEventListener(k.slice(2), v);
    else el.setAttribute(k, v === true ? "" : v);
  }
  for (const k of kids) if (k != null && k !== false) el.append(k);
  return el;
}

/** the game's HUD sprites (extracted to mc/gui/sprites/hud): ten icons for a value out of 20, full / half / empty. */
const HUD = {
  hp: ["heart/full", "heart/half", "heart/container"],
  food: ["food_full", "food_half", "food_empty"],
  armor: ["armor_full", "armor_half", "armor_empty"],
};
const hudImg = (n) => h("img", { src: `mc/gui/sprites/hud/${n}.png`, alt: "", draggable: "false" });

/** (re)draws one row of ten icons into box; skipped when the value did not change. */
function hudRow(box, kind, value) {
  const v = Math.max(0, Math.min(20, Math.round(value || 0)));
  if (box.dataset.v === String(v)) return;
  box.dataset.v = String(v);
  const [full, half, empty] = HUD[kind];
  const icons = [];
  for (let i = 0; i < 10; i++) {
    const n = v - i * 2;
    icons.push(h("span", {}, hudImg(empty), n >= 2 ? hudImg(full) : n === 1 ? hudImg(half) : null));
  }
  box.replaceChildren(...icons);
  box.title = `${{ hp: "Health", food: "Food", armor: "Armor" }[kind]}: ${v}/20`;
}

/**
 * puts new children in a list, animating only the ones that were not there before (by data-k). the lists are rebuilt
 * on every update; animating every item each time made the whole page flicker.
 */
function swap(box, kids) {
  const had = new Set([...box.children].map((c) => c.dataset.k));
  for (const k of kids) if (k.dataset.k != null && !had.has(k.dataset.k)) k.classList.add("enter");
  box.replaceChildren(...kids);
}

const STATE_TEXT = { offline: "Offline", connecting: "Connecting", joining: "Joining", online: "Online", waiting: "Reconnecting" };
const DIM = { overworld: "Overworld", the_nether: "Nether", the_end: "End" };
const capital = (s) => (s ? s[0].toUpperCase() + s.slice(1) : s);
const clamp = (v) => Math.max(0, Math.min(100, v));
/** a steady colour per name (the player's initial sits on it). */
const hue = (s) => [...s].reduce((a, c) => (a * 31 + c.charCodeAt(0)) % 360, 7);
const ago = (s) => (s < 60 ? `${s}s` : s < 3600 ? `${Math.floor(s / 60)}m` : `${Math.floor(s / 3600)}h`);

export function createFleet({ onData, toast }) {
  const state = {
    active: false,
    data: null,
    bots: [],
    selected: new Set(),
    targets: new Set(),
    rows: new Map(),
    events: [],
    lastSeq: 0,
    filter: "all",
    rosterFilter: "all",
    filledServer: false,
    timer: 0,
    view: "bots",
    cards: new Map(),
  };

  // ---------------------------------------------------------------- talking to the manager

  async function post(path, body) {
    try {
      const r = await fetch(path, {
        method: "POST",
        headers: { "Content-Type": "application/json", "X-Tobenate": "1" },
        body: JSON.stringify(body || {}),
      });
      const d = await r.json();
      if (!d.ok) { toast(d.error || "That did not work", true); return null; }
      poll();
      return d.result;
    } catch (e) {
      toast("Could not reach the bot manager: " + e.message, true);
      return null;
    }
  }

  // one poll loop: a poll asked for while one is running (after an order, a tab switch) runs right after it, and every
  // poll ends by scheduling the next one (the old "once" polls cleared the loop's timer and never set it again)
  let polling = false, again = false;
  async function poll() {
    clearTimeout(state.timer);
    state.timer = 0;
    if (polling) { again = true; return; }
    polling = true;
    try {
      const d = await (await fetch("/api/fleet?after=" + state.lastSeq, { cache: "no-store" })).json();
      state.data = d;
      state.bots = d.bots;
      onData(d, true);
      if (state.active) render(d);
      else addEvents(d.events, false);
    } catch {
      onData(null, false);
    } finally {
      polling = false;
    }
    if (again) { again = false; poll(); return; }
    state.timer = setTimeout(poll, state.active ? 700 : 2500);
  }

  function render(d) {
    swap($("summary"), kpis(d));
    if (!state.filledServer) {
      state.filledServer = true;
      $("cHost").value = d.server.host;
      $("cPort").value = d.server.port;
    }
    renderRows(d.bots);
    if (state.view === "plans") renderPlans(d);
    renderPlayers(d);
    renderOps(d);
    addEvents(d.events, true);
    renderOrdersFor();
  }

  function kpis(d) {
    const bots = d.bots, n = bots.length;
    if (!n) return [h("span.kpi", { text: "No bots yet" })];
    const online = bots.filter((b) => b.state === "online").length;
    const hunting = bots.filter((b) => b.info && (b.info.assigned || b.squad)).length;
    const kitted = bots.filter((b) => b.ready).length;
    const war = (d.war || [])[0];
    const dead = bots.filter((b) => b.info && b.info.dead).length;
    const k = (cls, num, label) => h("span.kpi" + (cls ? "." + cls : ""), { "data-k": cls }, h("i"), h("b", { text: String(num) }), label);
    return [
      k("on", `${online}/${n}`, "online"),
      hunting ? k("hunt", hunting, `hunting ${d.hunt.length} target${d.hunt.length === 1 ? "" : "s"}`) : null,
      war ? k("hunt", war.mode, war.why) : null,
      war ? k("on", `${kitted}/${n}`, "kitted for war") : null,
      war && war.home ? k("", `${war.home.x} ${war.home.z}`, `home (${war.beds} beds, stash ${Object.values(war.stash || {}).reduce((a, b) => a + b, 0)} items)`) : null,
      war && war.bases && war.bases.length ? k("dead", war.bases.length, `enemy base${war.bases.length === 1 ? "" : "s"} known (${war.bases.map((b) => `${(b.owners || []).join("/") || "?"} at ${b.x} ${b.z}`).join(", ")})`) : null,
      dead ? k("dead", dead, "dead") : null,
      h("span.kpi.mono", { "data-k": "addr", text: `${d.server.host}:${d.server.port}` }),
    ].filter(Boolean);
  }

  // ---------------------------------------------------------------- the roster

  function makeRow(b) {
    const r = {};
    const el = h("div.row", {},
      r.check = h("input", { type: "checkbox", "aria-label": "Select " + b.name }),
      h("div.who", {}, r.dot = h("i.dot"), h("div", {}, r.name = h("span.name", { text: b.name }), r.state = h("span.state"))),
      h("div.bars", {},
        r.hp = h("div.hudico"),
        r.food = h("div.hudico"),
        r.armor = h("div.hudico")),
      r.gear = h("div.gear", { title: "Gear score (armor and weapon)" }),
      h("div.doingc", {}, r.what = h("span.what"), r.tags = h("div.tags")),
      r.where = h("div.where.mono"),
      h("div.acts", {},
        r.plan = h("a.btn", { href: `/b/${encodeURIComponent(b.name)}/plan`, title: "This bot's plan" }, "Plan"),
        r.world = h("a.btn", { href: `/b/${encodeURIComponent(b.name)}/world/eyes`, title: "What it sees" }, "World"),
        r.toggle = h("button", {}),
        r.del = h("button.ghost.danger", { title: "Delete this bot" }, "Delete")));
    el.addEventListener("click", (ev) => {
      if (ev.target.closest("button, a")) return;
      if (ev.target === r.check) { select(b.name, r.check.checked); return; }
      select(b.name);
    });
    r.toggle.addEventListener("click", async () => {
      const cur = state.bots.find((x) => x.name === b.name);
      await post(cur && cur.state !== "offline" ? "/api/bots/stop" : "/api/bots/start", { names: [b.name] });
    });
    r.del.addEventListener("click", async () => {
      if (!confirm(`Delete ${b.name}? It leaves the server and is removed from the list.`)) return;
      state.selected.delete(b.name);
      await post("/api/bots/remove", { names: [b.name] });
    });
    return { el, r };
  }

  function visible(b) {
    switch (state.rosterFilter) {
      case "online": return b.state === "online";
      case "offline": return b.state !== "online";
      case "hunting": return !!(b.info && (b.info.assigned || b.squad));
      default: return true;
    }
  }

  function renderRows(bots) {
    const box = $("rows");
    const names = new Set(bots.map((b) => b.name));
    for (const [n, c] of state.rows) if (!names.has(n)) { c.el.remove(); state.rows.delete(n); state.selected.delete(n); }
    let i = 0;
    for (const b of bots) {
      let c = state.rows.get(b.name);
      if (!c) { c = makeRow(b); state.rows.set(b.name, c); }
      const show = visible(b);
      c.el.hidden = !show;
      if (box.children[i] !== c.el) box.insertBefore(c.el, box.children[i] || null);
      i++;
      if (!show) continue;
      const { el, r } = c, info = b.info, dead = !!(info && info.dead), on = b.state === "online" && info;
      const sel = state.selected.has(b.name);
      el.className = `row ${b.state}${sel ? " sel" : ""}`;
      r.check.checked = sel;
      r.dot.className = "dot " + (dead ? "dead" : b.state);
      r.state.textContent = dead ? "Dead" : b.state === "online" ? `Online · ${ago(b.seconds)}` : b.state === "offline" && b.why ? `Offline · ${b.why}` : STATE_TEXT[b.state] || b.state;
      r.toggle.textContent = b.state === "offline" ? "Join" : "Leave";
      if (on) {
        hudRow(r.hp, "hp", info.health);
        hudRow(r.food, "food", info.food);
        hudRow(r.armor, "armor", info.armor);
        r.gear.textContent = String(Math.round(info.gear ?? 0));
        r.what.textContent = capital(info.doing || "idle");
        r.what.className = "what" + (!info.doing || info.doing === "idle" ? " idle" : "");
        r.where.replaceChildren(`${Math.round(info.x)} ${Math.round(info.y)} ${Math.round(info.z)}`, h("small", { text: DIM[info.dimension] || info.dimension }));
      } else {
        for (const k of [r.hp, r.food, r.armor]) { k.replaceChildren(); delete k.dataset.v; }
        r.gear.replaceChildren();
        r.what.textContent = b.state === "offline" ? "Not connected" : (STATE_TEXT[b.state] || b.state) + "…";
        r.what.className = "what idle";
        r.where.replaceChildren();
      }
      const target = (info && info.assigned) || b.squad;
      const tags = [];
      if (target) {
        const op = state.data?.hunt.find((o) => o.target === target);
        tags.push(h("span.tag" + (op && op.striking ? ".strike" : ".hunt"), { text: (op && op.striking ? "Attacking " : "Hunting ") + target }));
      }
      if (b.kit != null && !b.ready) tags.push(h("span.tag.rest", { text: `Kit ${Math.round(b.kit * 100)}%` }));
      if (b.ready) tags.push(h("span.tag.hunt", { text: "Kitted for war" }));
      if (b.autoGoal && !target) tags.push(h("span.tag", { text: "Goal: " + b.autoGoal }));
      r.tags.replaceChildren(...tags);
    }
    $("rosterCount").textContent = bots.length ? String(bots.length) : "";
    $("empty").hidden = bots.length > 0;
    $("rows").hidden = bots.length === 0;
    document.querySelector(".rcols").hidden = bots.length === 0;
    const all = $("selAll");
    all.checked = bots.length > 0 && bots.every((b) => state.selected.has(b.name));
    all.indeterminate = !all.checked && state.selected.size > 0;
  }

  function select(name, on) {
    const want = on ?? !state.selected.has(name);
    if (want) state.selected.add(name); else state.selected.delete(name);
    const c = state.rows.get(name);
    if (c) { c.el.classList.toggle("sel", want); c.r.check.checked = want; }
    renderOrdersFor();
    if (state.data) renderRows(state.data.bots);
  }

  // (decided once: selecting bot by bot re-rendered the box after the first, which then read "not all" and the rest
  // were unselected again)
  $("selAll").addEventListener("change", (ev) => {
    const on = ev.target.checked;
    for (const b of state.bots) {
      if (state.rows.get(b.name)?.el.hidden) continue;
      if (on) state.selected.add(b.name); else state.selected.delete(b.name);
    }
    renderOrdersFor();
    if (state.data) renderRows(state.data.bots);
  });
  $("rosterFilter").addEventListener("click", (ev) => {
    const b = ev.target.closest("button[data-f]");
    if (!b) return;
    state.rosterFilter = b.dataset.f;
    document.querySelectorAll("#rosterFilter button").forEach((x) => x.classList.toggle("on", x === b));
    if (state.data) renderRows(state.data.bots);
  });

  // ---------------------------------------------------------------- plans: every bot's plan at once

  function setView(v) {
    state.view = v;
    document.querySelectorAll("#fleetView button").forEach((b) => b.classList.toggle("on", b.dataset.v === v));
    document.querySelector(".roster").hidden = v !== "bots";
    $("plans").hidden = v !== "plans";
    try { localStorage.setItem("tobenate.fleetView", v); } catch { /* private window */ }
    if (state.data && v === "plans") renderPlans(state.data);
  }
  $("fleetView").addEventListener("click", (ev) => {
    const b = ev.target.closest("button[data-v]");
    if (b) setView(b.dataset.v);
  });

  function makeCard(name) {
    const c = {};
    c.el = h("div.pcard.enter", { title: `Open ${name}'s plan`, onclick: () => { location.href = `/b/${encodeURIComponent(name)}/plan`; } },
      h("div.ph", {}, c.dot = h("i.dot"), h("b", { text: name }), c.hp = h("span.hp")),
      h("div.hudcol", {}, c.hearts = h("div.hudico"), c.food = h("div.hudico"), c.armor = h("div.hudico")),
      c.reflex = h("div.reflex"),
      c.chain = h("ul.chain"),
      c.road = h("div.road"));
    return c;
  }

  function renderPlans(d) {
    const box = $("planCards");
    const names = new Set(d.bots.map((b) => b.name));
    for (const [n, c] of state.cards) if (!names.has(n)) { c.el.remove(); state.cards.delete(n); }
    d.bots.forEach((b, i) => {
      let c = state.cards.get(b.name);
      if (!c) { c = makeCard(b.name); state.cards.set(b.name, c); }
      if (box.children[i] !== c.el) box.insertBefore(c.el, box.children[i] || null);
      const info = b.info, on = b.state === "online" && info;
      c.el.classList.toggle("offline", !on);
      c.dot.className = "dot " + (info && info.dead ? "dead" : b.state);
      c.hp.textContent = on ? `${Math.ceil(info.health)} hp · ${info.food} food` : STATE_TEXT[b.state] || b.state;
      if (on) { hudRow(c.hearts, "hp", info.health); hudRow(c.food, "food", info.food); hudRow(c.armor, "armor", info.armor); }
      else for (const k of [c.hearts, c.food, c.armor]) { k.replaceChildren(); delete k.dataset.v; }
      c.hearts.parentNode.hidden = !on;
      c.reflex.textContent = on && info.reflex ? "now: " + info.reflex : "";
      c.reflex.hidden = !(on && info.reflex);
      const chain = on && info.chain && info.chain.length ? info.chain : [{ label: on ? "idle" : "not connected", status: "" }];
      const sig = JSON.stringify(chain) + JSON.stringify(on ? info.roadmap : null);
      if (c.sig === sig) return;
      c.sig = sig;
      c.chain.className = "chain" + (on && info.chain && info.chain.length ? "" : " idle");
      c.chain.replaceChildren(...chain.map((s) => h("li." + (s.status || "idle"), { title: s.label, text: capital(s.label) })));
      const road = on && info.roadmap;
      c.road.hidden = !road;
      if (road) {
        const done = road.filter((m) => m.status === "done").length;
        c.road.replaceChildren(
          h("div.rbar", { title: `${done} of ${road.length} milestones` }, ...road.map((m) => h("i." + m.status, { title: m.label }))),
          ...road.filter((m) => m.status === "active" || m.status === "failed").slice(0, 2).map((m) => h("span." + m.status, { text: (m.status === "failed" ? "stuck: " : "now: ") + m.label })),
          h("span", { text: `${done}/${road.length} done` + (road.find((m) => m.status === "pending") ? ` · next ${road.find((m) => m.status === "pending").label}` : "") }));
      }
    });
    renderEnd(d);
  }

  /** the fleet's end run: who carries how many eyes, the scout, what the fleet has found. */
  function renderEnd(d) {
    const panel = $("endPanel");
    const run = d.endRun || [];
    panel.hidden = run.length < 1;
    if (!run.length) return;
    const eyes = run.reduce((a, r) => a + r.eyes, 0), worth = run.reduce((a, r) => a + r.worth, 0);
    const atPortal = run.filter((r) => r.stage === "portal").length, inEnd = run.filter((r) => r.dim === "the_end").length;
    const PLACE = { nether_portal: "nether portal", fortress: "fortress", warped_forest: "warped forest", stronghold: "stronghold (estimate)", end_portal: "end portal" };
    const sig = JSON.stringify([run, d.places]);
    if (panel.dataset.sig === sig) return;
    panel.dataset.sig = sig;
    panel.replaceChildren(
      h("h2", {}, "End run", h("span.for", { text: `${run.length} bot${run.length > 1 ? "s" : ""} together` })),
      h("div.estats", {},
        h("span.kpi.on", {}, h("i"), h("b", { text: String(eyes) }), " eyes made"),
        h("span.kpi", { title: "eyes the fleet's rods and pearls make" }, h("b", { text: String(worth) }), " eyes' worth"),
        h("span.kpi", { title: "the portal has 12 frames" }, h("b", { text: "12" }), " frames"),
        atPortal ? h("span.kpi", {}, h("b", { text: String(atPortal) }), " at the portal") : null,
        inEnd ? h("span.kpi.hunt", {}, h("i"), h("b", { text: String(inEnd) }), " in the end") : null),
      h("div.eteam", {}, ...run.map((r, i) => h("span" + (i === 0 ? ".scout" : ""), { title: `${r.bot}: ${r.stage || "starting"} (${r.dim})${i === 0 ? ", the scout" : ""}` },
        r.bot, h("b", { text: `${r.eyes}/${r.worth}` })))),
      (d.places || []).length
        ? h("div.eplaces", {}, ...(d.places || []).map((p) => h("div", {}, h("b", { text: (PLACE[p.name] || p.name) + ": " }), `${p.x} ${p.y} ${p.z} (${p.dim.replace("the_", "")}), found by ${p.by}`)))
        : h("div.eplaces", { text: "nothing found yet: portals, fortresses and the stronghold show up here and every bot uses them" }));
  }

  // (?view=plans opens it directly; otherwise the view last used)
  try { if ((new URLSearchParams(location.search).get("view") || localStorage.getItem("tobenate.fleetView")) === "plans") setView("plans"); } catch { /* private window */ }

  // ---------------------------------------------------------------- the hunt

  function renderPlayers(d) {
    const box = $("players");
    const names = new Set(d.players.map((p) => p.name));
    for (const t of [...state.targets]) if (!names.has(t)) state.targets.delete(t);
    const sig = JSON.stringify(d.players.map((p) => [p.name, p.hunters, p.seen?.gear, state.targets.has(p.name)]));
    if (box.dataset.sig !== sig) {
      box.dataset.sig = sig;
      box.replaceChildren(...d.players.map((p) => {
        const gear = p.seen && p.seen.gear != null ? Math.round(p.seen.gear) : null;
        const tip = p.seen
          ? `${p.name}: seen ${ago(p.seen.ago)} ago at ${p.seen.x} ${p.seen.y} ${p.seen.z} (${DIM[p.seen.dim] || p.seen.dim}) by ${p.seen.by}` + (gear != null ? `, gear ${gear}` : "")
          : `${p.name}: none of the bots has seen them yet`;
        return h("button.pl" + (state.targets.has(p.name) ? ".on" : ""), { type: "button", title: tip, onclick: () => toggleTarget(p.name) },
          h("span.ini", { text: p.name.slice(0, 1).toUpperCase(), style: `background:hsl(${hue(p.name)} 35% 28%)` }),
          h("b", { text: p.name }),
          gear != null ? h("small", { text: "g" + gear }) : null,
          p.hunters ? h("small", { text: `×${p.hunters}` }) : null);
      }));
    }
    const n = state.targets.size;
    $("oHunt").disabled = n === 0;
    $("oHunt").textContent = n === 0 ? "Hunt selected" : n === 1 ? `Hunt ${[...state.targets][0]}` : `Hunt these ${n}`;
    $("huntCount").textContent = d.players.length ? `${d.players.length} on` : "";
  }

  function toggleTarget(name) {
    if (state.targets.has(name)) state.targets.delete(name); else state.targets.add(name);
    if (state.data) renderPlayers(state.data);
  }

  function renderOps(d) {
    const box = $("ops");
    const byName = new Map(d.bots.map((b) => [b.name, b]));
    swap(box, d.hunt.map((o) => {
      const crew = [...new Set([...o.assigned, ...o.squad])].sort();
      const inSquad = new Set(o.squad);
      const w = Math.max(1, Math.min(5, Math.round(o.weight ?? 1)));
      const s = o.seen;
      const where = s ? `${s.x} ${s.z} ${DIM[s.dim] || s.dim}, ${ago(s.ago)} ago` : "not seen yet";
      const ph = o.phases || {};
      const count = (k) => Object.values(ph).filter((v) => v === k).length;
      const fighting = count("fighting"), ready = count("ready");
      const need = Math.min(o.need || 1, Object.keys(ph).length || 1);
      const status = fighting ? "Fighting" : o.striking ? "Going in" : Object.keys(ph).length > 1 && ready ? `Gathering ${ready}/${need}` : s && s.ago < 10 ? "Closing in" : "Searching";
      const PH = { fighting: "fighting", ready: "at the rally point", coming: "on the way", away: "getting kit" };
      return h("div.op" + (o.striking || fighting ? ".striking" : ""), { "data-k": o.target },
        h("div.oph", {},
          h("span.weight", { title: `Threat ${o.weight ?? "?"} (from their gear): more hunters go to the dangerous ones, ${o.need || 2} go in together` },
            ...[1, 2, 3, 4, 5].map((i) => h("i" + (i <= w ? ".f" : "")))),
          h("b", { text: o.target }),
          h("span.tag" + (o.striking || fighting ? ".strike" : ".hunt"), { text: status })),
        h("div.opm", { text: [where, s && s.gear != null ? `gear ${Math.round(s.gear)}` : null, s && s.health != null ? `${Math.ceil(s.health)} hp` : null].filter(Boolean).join(" · ") }),
        h("div.crew", {}, ...crew.map((n) => {
          const b = byName.get(n);
          const p = ph[n] || (inSquad.has(n) ? "coming" : "away");
          const cls = "." + p;
          return h("span" + cls, { title: `${n}: ${PH[p] || p}` }, h("i"), n);
        })));
    }));
  }

  $("oHunt").addEventListener("click", () => {
    const names = [...state.targets];
    if (!names.length) return;
    sendLine(`!hunt ${names.join(" ")}`);
  });
  $("oHuntAll").addEventListener("click", () => sendLine("!hunt all"));

  // ---------------------------------------------------------------- orders

  /** who an order goes to: the selected bots, or every bot when none is selected. */
  function orderTargets() {
    const sel = state.bots.filter((b) => state.selected.has(b.name));
    return sel.length ? sel : state.bots;
  }

  function renderOrdersFor() {
    const sel = state.bots.filter((b) => state.selected.has(b.name)).length;
    const online = state.bots.filter((b) => b.state === "online").length;
    const text = sel ? `${sel} selected` : online ? `all ${online} online` : "nobody online";
    $("ordersFor").textContent = "to " + text;
    $("selInfo").textContent = sel ? `${sel} selected` : "";
  }

  async function sendLine(line) {
    const r = await post("/api/bots/command", { names: orderTargets().map((b) => b.name), line });
    if (r) toast(`${line}  →  ${r.sent} bot${r.sent === 1 ? "" : "s"}`);
  }

  document.querySelectorAll(".fleet [data-line]").forEach((b) => b.addEventListener("click", () => sendLine(b.dataset.line)));

  $("oGetForm").addEventListener("submit", (ev) => {
    ev.preventDefault();
    const item = $("oItem").value.trim().toLowerCase().replace(/\s+/g, "_");
    if (!item) { toast("Which item?", true); return; }
    sendLine(`!get ${Math.max(1, parseInt($("oQty").value, 10) || 1)} ${item}`);
  });

  $("oFree").addEventListener("submit", (ev) => {
    ev.preventDefault();
    const line = $("oLine").value.trim();
    if (!line) return;
    sendLine(line);
    $("oLine").value = "";
  });

  document.querySelectorAll(".fleet [data-act]").forEach((b) => b.addEventListener("click", async () => {
    const act = b.dataset.act;
    const sel = state.bots.filter((x) => state.selected.has(x.name)).map((x) => x.name);
    if (act === "remove") {
      if (!sel.length) { toast("Select the bots to delete first.", true); return; }
      if (!confirm(`Delete ${sel.length} bot${sel.length === 1 ? "" : "s"}? They leave the server and are removed from the list.`)) return;
      await post("/api/bots/remove", { names: sel });
      return;
    }
    // join: the selected ones, or every one that is offline. leave: the selected ones, or all
    const names = sel.length ? sel : act === "start" ? state.bots.filter((x) => x.state === "offline").map((x) => x.name) : state.bots.map((x) => x.name);
    if (!names.length) { toast(act === "start" ? "Everyone has already joined." : "Nobody to take off the server.", true); return; }
    await post("/api/bots/" + act, { names });
  }));

  // ---------------------------------------------------------------- making bots

  const dialog = $("newDialog");
  const openNew = () => { updateHint(); dialog.showModal(); $("cName").select(); };
  $("newBtn").addEventListener("click", openNew);
  $("emptyNew").addEventListener("click", openNew);
  $("newCancel").addEventListener("click", () => dialog.close());
  $("newClose").addEventListener("click", () => dialog.close());
  dialog.addEventListener("click", (ev) => { if (ev.target === dialog) dialog.close(); });

  function updateHint() {
    const name = $("cName").value.trim();
    const n = Math.max(1, Math.min(40, parseInt($("cCount").value, 10) || 1));
    const hint = $("cHint");
    const ok = /^[A-Za-z0-9_]{3,16}$/.test(n === 1 ? name : name + n);
    hint.className = "hint" + (name && !ok ? " bad" : "");
    hint.replaceChildren();
    if (!name) hint.textContent = "Give them a name.";
    else if (!ok) hint.textContent = "Names are 3 to 16 letters, digits or underscores.";
    else if (n === 1) hint.append("One bot called ", h("b", { text: name }), ".");
    else hint.append(`${n} bots: `, h("b", { text: `${name}1` }), " to ", h("b", { text: `${name}${n}` }), ".");
    document.querySelectorAll("#cChips button").forEach((c) => c.classList.toggle("on", parseInt(c.dataset.n, 10) === n));
    $("cGo").textContent = n === 1 ? "Create bot" : `Create ${n} bots`;
    $("cGo").disabled = !ok;
  }
  $("cName").addEventListener("input", updateHint);
  $("cCount").addEventListener("input", updateHint);
  document.querySelectorAll("#cChips button").forEach((b) => b.addEventListener("click", () => { $("cCount").value = b.dataset.n; updateHint(); }));

  $("createForm").addEventListener("submit", async (ev) => {
    ev.preventDefault();
    const start = $("cStart").checked;
    const r = await post("/api/bots/create", {
      name: $("cName").value.trim(),
      count: parseInt($("cCount").value, 10) || 1,
      host: $("cHost").value.trim(),
      port: parseInt($("cPort").value, 10) || null,
      viewDistance: parseInt($("cView").value, 10) || null,
      autoGoal: $("cGoal").value,
      start,
    });
    if (r) {
      dialog.close();
      toast(`${r.made.length} bot${r.made.length === 1 ? "" : "s"} created${start ? ", joining now" : ""}`);
      state.selected.clear();
    }
  });

  // ---------------------------------------------------------------- events

  function addEvents(list, draw) {
    if (list && list.length) {
      for (const e of list) { state.events.push(e); state.lastSeq = Math.max(state.lastSeq, e.seq); }
      if (state.events.length > 600) state.events.splice(0, state.events.length - 600);
    }
    if (!draw) return;
    const log = $("events");
    const stick = log.scrollTop + log.clientHeight >= log.scrollHeight - 30;
    if (log.dataset.drawn !== "1") {
      log.dataset.drawn = "1";
      log.replaceChildren(...state.events.filter(passes).map(line));
      log.scrollTop = log.scrollHeight;
      return;
    }
    for (const e of list || []) if (passes(e)) log.append(line(e));
    while (log.children.length > 600) log.firstChild.remove();
    if (stick) log.scrollTop = log.scrollHeight;
  }

  function passes(e) {
    switch (state.filter) {
      case "all": return true;
      case "warn": return e.level === "WARN" || e.level === "ERROR";
      case "fleet": return e.text.startsWith("[fleet]");
      default: return e.level === state.filter;
    }
  }

  function line(e) {
    const fleet = e.text.startsWith("[fleet]");
    return h("div." + e.level + (fleet ? ".fleet" : ""), {},
      h("span.tm", { text: e.time }),
      e.bot ? h("span.bot", { text: e.bot }) : null,
      fleet ? e.text.slice(8) : e.text);
  }

  $("evFilters").addEventListener("click", (ev) => {
    const b = ev.target.closest("button[data-f]");
    if (!b) return;
    state.filter = b.dataset.f;
    document.querySelectorAll("#evFilters button").forEach((x) => x.classList.toggle("on", x === b));
    const log = $("events");
    log.replaceChildren(...state.events.filter(passes).map(line));
    log.scrollTop = log.scrollHeight;
  });

  window.addEventListener("keydown", (ev) => {
    if (!state.active || ev.target.closest("input, textarea, select") || dialog.open) return;
    if ((ev.ctrlKey || ev.metaKey) && ev.key === "a") { ev.preventDefault(); for (const b of state.bots) select(b.name, true); }
    if (ev.key === "Escape") for (const b of state.bots) select(b.name, false);
    if (ev.key === "n" || ev.key === "N") { ev.preventDefault(); openNew(); }
  });

  poll();
  return {
    setActive(on) {
      const was = state.active;
      state.active = on;
      if (on && !was) { $("events").dataset.drawn = ""; if (state.data) render(state.data); poll(); }
    },
    bots: () => state.bots,
  };
}
