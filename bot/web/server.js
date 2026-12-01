// tobenate server tab: the minecraft server next to the bots. its state, start / stop / restart, the console log
// with a command line (commands go over rcon), quick world switches, the players (game mode, op, heal, kick) and
// the bots as a group, the server.properties settings that are safe to change, and a new world. every name and
// log line is set as text (they come from the game and could hold anything).
const $ = (id) => document.getElementById(id);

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

/**
 * puts new children in a list, animating only the ones that were not there before (by data-k). the lists are rebuilt
 * on every update; animating every item each time made the whole page flicker.
 */
function swap(box, kids) {
  const had = new Set([...box.children].map((c) => c.dataset.k));
  for (const k of kids) if (k.dataset.k != null && !had.has(k.dataset.k)) k.classList.add("enter");
  box.replaceChildren(...kids);
}

const hue = (s) => [...s].reduce((a, c) => (a * 31 + c.charCodeAt(0)) % 360, 7);
const STATE = {
  running: ["Running", "on"], stopped: ["Stopped", "off"], starting: ["Starting", "busy"], stopping: ["Stopping", "busy"],
  restarting: ["Restarting", "busy"], "making a new world": ["Making a new world", "busy"], missing: ["No server found", "off"],
};
// the lines a running server repeats all the time
const NOISE = /standing on air - force-sending|Can't keep up!|moved too quickly|moved wrongly|Thread RCON Client|RCON Client .* shutting down/;
const LINE = /^\[(\d\d:\d\d:\d\d)\] \[([^\]]*?)\/(\w+)\]: (.*)$/;
const MAX_LINES = 800;
const LABELS = {
  motd: "Message of the day", difficulty: "Difficulty", gamemode: "Game mode for new players", pvp: "PvP",
  hardcore: "Hardcore", "max-players": "Max players", "view-distance": "View distance", "simulation-distance": "Simulation distance",
  "spawn-protection": "Spawn protection", "online-mode": "Online mode (real accounts only)", "white-list": "Whitelist",
  "allow-flight": "Allow flight", "level-seed": "Seed (new worlds)", "spawn-monsters": "Monsters",
};

export function createServer({ toast, onStatus }) {
  const st = {
    active: false, status: null, offset: 0, lines: [], filter: "all", noise: true,
    history: [], hist: -1, keep: null, diff: "", time: null, propsKey: "", changed: {},
    timer: 0, logTimer: 0, queryAt: 0,
  };

  async function get(path) {
    const r = await fetch(path);
    return r.json();
  }

  async function post(path, body, quiet) {
    try {
      const r = await fetch(path, { method: "POST", headers: { "Content-Type": "application/json", "X-Tobenate": "1" }, body: JSON.stringify(body || {}) });
      const d = await r.json();
      if (!d.ok) { if (!quiet) toast(d.error || "That did not work", true); return null; }
      return d.result;
    } catch (e) {
      if (!quiet) toast("Could not reach the bot manager: " + e.message, true);
      return null;
    }
  }

  /** a server command; the reply goes into the console (and back to the caller). */
  async function cmd(line, { quiet = false, echo = true } = {}) {
    if (echo) addLocal("> /" + line, "you");
    const r = await post("/api/server/command", { line }, quiet);
    if (r && echo && r.output) for (const l of r.output.split("\n")) if (l.trim()) addLocal(l, "reply");
    return r ? r.output : null;
  }

  // ---------------------------------------------------------------- status

  // (one loop: a poll asked for while one runs, after a command say, runs once that one is done instead of starting a second loop)
  let polling = false, again = false;
  async function poll() {
    clearTimeout(st.timer);
    st.timer = 0;
    if (polling) { again = true; return; }
    polling = true;
    try {
      const d = await get("/api/server");
      st.status = d;
      render(d);
      if (onStatus) onStatus(d);
      if (st.active && d.rcon.up && Date.now() - st.queryAt > 10000) { st.queryAt = Date.now(); query(); }
    } catch {
      if (onStatus) onStatus(null);
    } finally {
      polling = false;
    }
    if (again) { again = false; poll(); return; }
    st.timer = setTimeout(poll, st.active ? 2000 : 10000);
  }

  /** the live values the settings file does not have: keep inventory, difficulty right now, the time of day. */
  async function query() {
    const keep = await cmd("gamerule keep_inventory", { quiet: true, echo: false });
    const m = keep && keep.match(/(true|false)\s*$/i);
    st.keep = m ? m[1].toLowerCase() === "true" : null;
    const diff = await cmd("difficulty", { quiet: true, echo: false });
    const dm = diff && diff.match(/(peaceful|easy|normal|hard)/i);
    st.diff = dm ? dm[1].toLowerCase() : "";
    // ("time query day" on 26.x: "Timeline minecraft:day is at 6735 tick(s)"; older servers: "time query daytime")
    let t = await cmd("time query day", { quiet: true, echo: false });
    if (!t || !/ at \d+/.test(t)) t = await cmd("time query daytime", { quiet: true, echo: false });
    const tm = t && (t.match(/ at (\d+)/) || t.match(/(\d+)\s*$/));
    st.time = tm ? +tm[1] : null;
    renderWorld();
  }

  function render(d) {
    const [label, cls] = STATE[d.state] || [d.state, "busy"];
    const up = d.state === "running";
    const busy = cls === "busy";
    const kpis = [
      h("span.kpi." + cls, { "data-k": "state" }, h("i"), h("b", { text: label })),
      d.version ? h("span.kpi", { "data-k": "ver" }, "Minecraft ", h("b", { text: d.version })) : null,
      up ? h("span.kpi", { "data-k": "pl" }, h("b", { text: `${d.players.length}/${d.max}` }), " players") : null,
      h("span.kpi", { "data-k": "port" }, "Port ", h("b", { text: String(d.port) })),
      h("span.kpi" + (d.rcon.up ? ".on" : ""), { "data-k": "rcon", title: "Remote control: what the buttons and the command line use" }, h("i"), "Remote control ", h("b", { text: d.rcon.up ? "on" : d.rcon.on ? "after a restart" : "off" })),
    ];
    swap($("srvKpis"), kpis.filter(Boolean));
    $("srvStart").disabled = busy || up || d.state === "missing";
    $("srvStop").disabled = busy || !up || !d.rcon.up;
    $("srvRestart").disabled = busy || !up || !d.rcon.up;
    $("srvNewWorld").disabled = busy || d.state === "missing" || (up && !d.rcon.up);
    $("srvStop").title = d.rcon.up ? "Save and stop the server" : "Needs remote control (or type stop in the server window)";

    // the banner: what is missing before the page can do everything
    let title = "", text = "", btn = false;
    if (d.state === "missing") { title = "No server folder found. "; text = `Put the path of your server folder in ${d.settingsFile} and restart tobenate.`; }
    else if (!d.rcon.on) { title = "Commands are off. "; text = "Stop, Restart, the console and the buttons on the right talk to the server over remote control (RCON). Turning it on writes it into server.properties."; btn = true; }
    else if (up && !d.rcon.up) { title = "Remote control starts with the next server start. "; text = "This server was started before it was turned on: type stop in the server's own window, then press Start here."; }
    else if (d.error && busy === false && d.state !== "running") { title = "Last problem: "; text = d.error; }
    $("srvBanner").hidden = !title;
    $("srvBannerTitle").textContent = title;
    $("srvBannerText").textContent = text;
    $("srvBannerBtn").hidden = !btn;
    $("srvCmd").classList.toggle("off", !d.rcon.up);
    $("srvLine").disabled = !d.rcon.up;

    renderPlayers(d);
    renderProps(d);
    $("srvLevel").textContent = d.level;
    $("srvOld").textContent = d.oldWorlds.length ? `${d.oldWorlds.length} old world${d.oldWorlds.length > 1 ? "s" : ""} kept (newest ${d.oldWorlds[0]})` : "";
    document.querySelectorAll("#srvDiff button, [data-cmd], #srvKeep, [data-bots], #srvBring").forEach((b) => (b.disabled = !d.rcon.up));
  }

  function renderWorld() {
    $("srvKeep").textContent = `Keep items: ${st.keep == null ? "?" : st.keep ? "on" : "off"}`;
    $("srvKeep").classList.toggle("on", st.keep === true);
    document.querySelectorAll("#srvDiff button").forEach((b) => b.classList.toggle("on", b.dataset.d === st.diff));
    if (st.time != null) {
      const t = st.time % 24000, hh = Math.floor(t / 1000 + 6) % 24, mm = Math.floor((t % 1000) * 0.06);
      const night = t >= 13000 && t < 23000;
      $("srvTime").textContent = `${night ? "night" : "day"} ${String(hh).padStart(2, "0")}:${String(mm).padStart(2, "0")}`;
    } else $("srvTime").textContent = "";
  }

  // ---------------------------------------------------------------- players

  function renderPlayers(d) {
    const people = d.players.filter((p) => !p.bot);
    const bots = d.players.filter((p) => p.bot);
    $("srvCount").textContent = d.state === "running" ? `${people.length} + ${bots.length} bots` : "";
    const box = $("srvPlayers");
    const rows = people.map((p) => {
      const mode = (m, label) => h("button" + (p.mode === m ? ".on" : ""), { title: `Game mode ${m}`, onclick: () => cmd(`gamemode ${m} ${p.name}`).then(poll) }, label);
      return h("div.sp", { "data-k": p.name },
        h("span.ini", { style: `background:hsl(${hue(p.name)} 32% 30%)`, text: p.name[0].toUpperCase() }),
        h("div.spn", {}, h("b", { text: p.name }),
          h("small", { text: [p.mode, p.op ? "op" : null, p.ping >= 0 ? `${p.ping} ms` : null].filter(Boolean).join(" · ") })),
        h("div.seg.small", {}, mode("survival", "S"), mode("creative", "C"), mode("spectator", "Sp")),
        h("button.ghost", { title: p.op ? "Take operator away" : "Make operator", onclick: () => cmd(`${p.op ? "deop" : "op"} ${p.name}`).then(poll) }, p.op ? "Deop" : "Op"),
        h("button.ghost", { title: "Full health and food", onclick: () => heal([p.name]) }, "Heal"),
        h("button.ghost.danger", { title: "Kick from the server", onclick: () => confirm(`Kick ${p.name}?`, "They can join again straight away.", "Kick").then((ok) => ok && cmd(`kick ${p.name}`).then(poll)) }, "Kick"));
    });
    swap(box, rows);
    box.dataset.empty = d.state === "running" ? "Nobody but the bots is on" : "The server is not running";

    $("srvBots").hidden = !bots.length;
    $("srvBotsLbl").textContent = `${bots.length} bot${bots.length === 1 ? "" : "s"} online`;
    const sel = $("srvBringTo");
    const key = people.map((p) => p.name).join("|");
    if (sel.dataset.key !== key) {
      sel.dataset.key = key;
      const keepVal = sel.value;
      sel.replaceChildren(...people.map((p) => h("option", { value: p.name, text: p.name })));
      if (people.some((p) => p.name === keepVal)) sel.value = keepVal;
    }
    $("srvBring").disabled = !people.length || !d.rcon.up;
  }

  const botNames = () => (st.status ? st.status.players.filter((p) => p.bot).map((p) => p.name) : []);

  async function many(lines) {
    for (const l of lines) await cmd(l, { quiet: true });
    poll();
  }
  const heal = (names) => many(names.flatMap((n) => [`effect give ${n} minecraft:instant_health 1 10`, `effect give ${n} minecraft:saturation 2 10`]));

  $("srvBring").addEventListener("click", () => {
    const to = $("srvBringTo").value;
    if (to) many(botNames().map((b) => `tp ${b} ${to}`));
  });
  document.querySelectorAll("[data-bots]").forEach((b) => b.addEventListener("click", async () => {
    const names = botNames();
    if (!names.length) return;
    const what = b.dataset.bots;
    if (what === "heal") return heal(names);
    const ok = await confirm(what === "kill" ? `Kill all ${names.length} bots?` : `Empty all ${names.length} bots' inventories?`,
      what === "kill" ? "They respawn at spawn (and drop what they carry unless keep items is on)." : "Everything they carry is gone. This cannot be undone.",
      what === "kill" ? "Kill them" : "Clear");
    if (ok) many(names.map((n) => `${what} ${n}`));
  }));

  // ---------------------------------------------------------------- settings

  function renderProps(d) {
    const key = JSON.stringify(d.props);
    if (key === st.propsKey) return;
    st.propsKey = key;
    st.changed = {};
    $("srvPropsSave").disabled = true;
    const form = $("srvProps");
    form.replaceChildren(...Object.entries(d.kinds).map(([k, kind]) => {
      const v = d.props[k] ?? "";
      let input;
      // (a key the file does not have, like pvp on 26.x where it became a game rule: shown as the server's default)
      if (kind === "bool") input = h("select", { name: k }, v === "" ? h("option", { value: "", text: "Default" }) : null,
        h("option", { value: "true", text: "On" }), h("option", { value: "false", text: "Off" }));
      else if (kind === "int") input = h("input", { name: k, type: "number", min: "0", value: v });
      else if (kind === "text") input = h("input", { name: k, type: "text", value: v, spellcheck: "false" });
      else input = h("select", { name: k }, ...kind.split("|").map((o) => h("option", { value: o, text: o[0].toUpperCase() + o.slice(1) })));
      if (input.tagName === "SELECT") input.value = v;
      input.addEventListener("input", () => {
        if (input.value === v) delete st.changed[k]; else st.changed[k] = input.value;
        $("srvPropsSave").disabled = !Object.keys(st.changed).length;
      });
      return h("label.pf" + (kind === "text" ? ".wide" : ""), {}, h("span", { text: LABELS[k] || k }), input);
    }));
    $("srvPropsNote").textContent = d.state === "running" ? "used from the next start" : "";
  }

  $("srvPropsSave").addEventListener("click", async () => {
    const r = await post("/api/server/props", { props: st.changed });
    if (r) { toast(r.message); st.propsKey = ""; poll(); }
  });

  // ---------------------------------------------------------------- the console

  function classify(text, level) {
    if (level === "WARN" || level === "ERROR" || level === "FATAL") return "warn";
    if (/^(\[Not Secure\] )?<[^>]+> /.test(text) || /^\[[^\]]+: .*\]$/.test(text)) return "chat";
    if (/ (joined|left) the game$| logged in with entity id | lost connection: /.test(text)) return "join";
    return "info";
  }

  function lineEl(l) {
    const el = h("div." + l.kind + (l.level ? "." + l.level : ""));
    if (l.time) el.append(h("span.tm", { text: l.time }));
    el.append(document.createTextNode(l.text));
    return el;
  }

  function shown(l) {
    if (st.noise && l.noise) return false;
    return st.filter === "all" || l.kind === st.filter || (st.filter === "chat" && (l.kind === "you" || l.kind === "reply"));
  }

  function add(parsed) {
    const box = $("srvLog");
    const stick = box.scrollTop + box.clientHeight >= box.scrollHeight - 30;
    const frag = document.createDocumentFragment();
    for (const l of parsed) {
      st.lines.push(l);
      if (shown(l)) { const el = lineEl(l); el.classList.add("new"); frag.append(el); }
    }
    box.append(frag);
    if (st.lines.length > MAX_LINES) {
      st.lines.splice(0, st.lines.length - MAX_LINES);
      while (box.childElementCount > MAX_LINES) box.firstElementChild.remove();
    }
    if (stick) box.scrollTop = box.scrollHeight;
  }

  function addLocal(text, kind) {
    add([{ time: new Date().toTimeString().slice(0, 8), text, kind, level: "", noise: false }]);
  }

  function redraw() {
    const box = $("srvLog");
    box.replaceChildren(...st.lines.filter(shown).map(lineEl));
    box.scrollTop = box.scrollHeight;
  }

  let logPolling = false;
  async function pollLog() {
    clearTimeout(st.logTimer);
    if (!st.active || logPolling) return;   // (one already running schedules the next)
    logPolling = true;
    try {
      const d = await get("/api/server/log?since=" + st.offset);
      if (d.reset && st.offset > 0) { st.lines = []; $("srvLog").replaceChildren(); }
      st.offset = d.offset;
      add(d.lines.map((raw) => {
        const m = raw.match(LINE);
        const text = m ? m[4] : raw, level = m ? m[3] : "";
        return { time: m ? m[1] : "", text, level, kind: classify(text, level), noise: NOISE.test(text) };
      }));
    } catch { /* the manager is away: the status says so */ }
    finally { logPolling = false; }
    st.logTimer = setTimeout(pollLog, 1200);
  }

  $("srvFilters").addEventListener("click", (ev) => {
    const b = ev.target.closest("button");
    if (!b) return;
    st.filter = b.dataset.f;
    $("srvFilters").querySelectorAll("button").forEach((x) => x.classList.toggle("on", x === b));
    redraw();
  });
  $("srvNoise").addEventListener("change", (ev) => { st.noise = ev.target.checked; redraw(); });

  $("srvCmd").addEventListener("submit", (ev) => {
    ev.preventDefault();
    const line = $("srvLine").value.trim().replace(/^\//, "");
    if (!line) return;
    st.history = [line, ...st.history.filter((x) => x !== line)].slice(0, 50);
    st.hist = -1;
    $("srvLine").value = "";
    cmd(line).then(() => { if (/^(gamerule|difficulty|time|op|deop|gamemode)\b/.test(line)) { st.queryAt = 0; poll(); } });
  });
  $("srvLine").addEventListener("keydown", (ev) => {
    if (ev.key !== "ArrowUp" && ev.key !== "ArrowDown") return;
    ev.preventDefault();
    st.hist = Math.max(-1, Math.min(st.history.length - 1, st.hist + (ev.key === "ArrowUp" ? 1 : -1)));
    $("srvLine").value = st.hist >= 0 ? st.history[st.hist] : "";
  });

  // ---------------------------------------------------------------- the buttons

  document.querySelectorAll("[data-cmd]").forEach((b) => b.addEventListener("click", () => cmd(b.dataset.cmd).then(() => { st.queryAt = 0; poll(); })));
  $("srvKeep").addEventListener("click", async () => {
    await cmd(`gamerule keep_inventory ${st.keep ? "false" : "true"}`);
    st.queryAt = 0;
    poll();
  });
  $("srvDiff").addEventListener("click", async (ev) => {
    const b = ev.target.closest("button");
    if (!b) return;
    await cmd(`difficulty ${b.dataset.d}`);
    st.queryAt = 0;
    poll();
  });

  async function act(path, question, text, yes) {
    if (question && !(await confirm(question, text, yes))) return;
    const r = await post(path);
    if (r) toast(r.message);
    poll();
  }
  $("srvStart").addEventListener("click", () => act("/api/server/start"));
  $("srvStop").addEventListener("click", () => act("/api/server/stop", "Stop the server?", "It saves the world, then closes. Everyone on it (bots too) is disconnected.", "Stop it"));
  $("srvRestart").addEventListener("click", () => act("/api/server/restart", "Restart the server?", "Everyone is disconnected for a minute or so; the bots reconnect by themselves.", "Restart"));
  $("srvNewWorld").addEventListener("click", () => act("/api/server/newworld", "Start a new world?",
    `The server stops, this world is kept as ${st.status ? st.status.level : "world"}_old_<time> and a fresh one is made. The bots forget the old world.`, "New world"));
  $("srvBannerBtn").addEventListener("click", () => act("/api/server/rcon"));

  // ---------------------------------------------------------------- confirm dialog

  function confirm(title, text, yes) {
    const dlg = $("srvConfirm");
    $("srvConfirmTitle").textContent = title;
    $("srvConfirmText").textContent = text || "";
    $("srvConfirmYes").textContent = yes || "Yes";
    return new Promise((resolve) => {
      dlg.addEventListener("close", () => resolve(dlg.returnValue === "yes"), { once: true });
      dlg.returnValue = "";
      dlg.showModal();
    });
  }

  poll();
  return {
    setActive(on) {
      if (on === st.active) return;
      st.active = on;
      if (on) { st.queryAt = 0; poll(); pollLog(); }
      else clearTimeout(st.logTimer);
    },
  };
}
