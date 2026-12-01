// the world around the bot in 3D, drawn the way the game draws it:
//  - every block from its blockstate and model (doors, beds, stairs, torches, plants, fences...), the game's textures,
//    biome tints, face shading, smooth lighting with ambient occlusion from the real sky and block light, which a
//    shader turns into colour (so day and night change without rebuilding anything)
//  - chests and mobs from the game's entity models (baked by tools/webassets/EntityModels.java), dropped items as
//    spinning sprites, the bot's held item and the crack on the block it digs
// it only draws while the World tab is open and the page is visible, and only rebuilds when the bot reports a change.
import * as THREE from "three";
import { OrbitControls } from "three/addons/controls/OrbitControls.js";
import { load as loadMeta, img, texUrl, itemIcon } from "./mc.js";
import { Hand } from "./hand3d.js";

// the game does its colour maths on the texture values as they are (no linear light): so does this view
THREE.ColorManagement.enabled = false;

const ATLAS = 2048, TILE = 16, PER_ROW = ATLAS / TILE;   // 16384 tiles; the game's blocks use ~1350
const DIRS = {
  up: [0, 1, 0], down: [0, -1, 0], north: [0, 0, -1], south: [0, 0, 1], west: [-1, 0, 0], east: [1, 0, 0],
};
const SHADE = { up: 1.0, down: 0.5, north: 0.8, south: 0.8, west: 0.6, east: 0.6 };

let data = null;   // blockstates, models, entity models, entity textures

async function loadData() {
  if (data) return data;
  const meta = await loadMeta();
  const get = (n) => fetch(`mc/${n}.json`).then((r) => r.json());
  const [states, models, entities, entityTex] = await Promise.all([get("blockstates"), get("models"), get("entities"), get("entity_textures")]);
  data = { meta, states, models, entities, entityTex };
  return data;
}

// ---------------------------------------------------------------- blockstate -> models

function parseProps(s) {
  const o = {};
  if (s) for (const kv of s.split(",")) { const [k, v] = kv.split("="); o[k] = v; }
  return o;
}
function matches(when, props) {
  if (when.OR) return when.OR.some((w) => matches(w, props));
  if (when.AND) return when.AND.every((w) => matches(w, props));
  return Object.entries(when).every(([k, v]) => String(v).split("|").includes(props[k]));
}
/** the models (with their x / y rotation) that make up one block state. */
function modelsFor(name, propsStr) {
  const st = data.states[name];
  if (!st) return [];
  const props = parseProps(propsStr);
  const pick = (a) => (Array.isArray(a) ? a[0] : a);
  if (st.variants) {
    for (const [key, v] of Object.entries(st.variants)) {
      if (key === "" || key.split(",").every((kv) => { const [k, val] = kv.split("="); return props[k] === val; })) return [pick(v)];
    }
    return [pick(Object.values(st.variants)[0])];
  }
  return (st.multipart || []).filter((p) => !p.when || matches(p.when, props)).map((p) => pick(p.apply));
}

// ---------------------------------------------------------------- geometry helpers

function rotY(p, deg) {   // the blockstate's y: clockwise seen from above, about the block centre
  let [x, y, z] = [p[0] - 8, p[1], p[2] - 8];
  for (let i = 0; i < ((deg / 90) % 4 + 4) % 4; i++) [x, z] = [-z, x];
  return [x + 8, y, z + 8];
}
function rotX(p, deg) {
  let [x, y, z] = [p[0], p[1] - 8, p[2] - 8];
  for (let i = 0; i < ((deg / 90) % 4 + 4) % 4; i++) [y, z] = [z, -y];
  return [x, y + 8, z + 8];
}
function rotDir(d, rx, ry) {
  let v = DIRS[d];
  let p = rotY(rotX([v[0] * 8 + 8, v[1] * 8 + 8, v[2] * 8 + 8], rx), ry);
  p = [Math.round((p[0] - 8) / 8), Math.round((p[1] - 8) / 8), Math.round((p[2] - 8) / 8)];
  for (const [k, w] of Object.entries(DIRS)) if (w[0] === p[0] && w[1] === p[1] && w[2] === p[2]) return k;
  return d;
}
function elementRotate(p, r) {
  if (!r || !r.angle) return p;
  const a = (r.angle * Math.PI) / 180, c = Math.cos(a), s = Math.sin(a), o = r.origin;
  let [x, y, z] = [p[0] - o[0], p[1] - o[1], p[2] - o[2]];
  const k = r.rescale ? 1 / Math.cos(a) : 1;
  if (r.axis === "y") [x, z] = [(x * c + z * s) * k, (-x * s + z * c) * k];
  else if (r.axis === "x") [y, z] = [(y * c - z * s) * k, (y * s + z * c) * k];
  else [x, y] = [(x * c - y * s) * k, (x * s + y * c) * k];
  return [x + o[0], y + o[1], z + o[2]];
}
/** the four corners of an element face (top-left, bottom-left, bottom-right, top-right, seen from outside). */
function faceCorners(d, f, t) {
  const [x1, y1, z1] = f, [x2, y2, z2] = t;
  switch (d) {
    case "up": return [[x1, y2, z1], [x1, y2, z2], [x2, y2, z2], [x2, y2, z1]];
    case "down": return [[x1, y1, z2], [x1, y1, z1], [x2, y1, z1], [x2, y1, z2]];
    case "north": return [[x2, y2, z1], [x2, y1, z1], [x1, y1, z1], [x1, y2, z1]];
    case "south": return [[x1, y2, z2], [x1, y1, z2], [x2, y1, z2], [x2, y2, z2]];
    case "west": return [[x1, y2, z1], [x1, y1, z1], [x1, y1, z2], [x1, y2, z2]];
    default: return [[x2, y2, z2], [x2, y1, z2], [x2, y1, z1], [x2, y2, z1]];
  }
}
function defaultUv(d, f, t) {
  const [x1, y1, z1] = f, [x2, y2, z2] = t;
  switch (d) {
    case "up": return [x1, z1, x2, z2];
    case "down": return [x1, 16 - z2, x2, 16 - z1];
    case "north": return [16 - x2, 16 - y2, 16 - x1, 16 - y1];
    case "south": return [x1, 16 - y2, x2, 16 - y1];
    case "west": return [z1, 16 - y2, z2, 16 - y1];
    default: return [16 - z2, 16 - y2, 16 - z1, 16 - y1];
  }
}

// ---------------------------------------------------------------- the shader: textures x tint x shade x light

const blockVertex = `
attribute vec2 light;
varying vec2 vUv; varying vec3 vColor; varying vec2 vLight; varying float vDepth;
void main() {
  vUv = uv; vColor = color; vLight = light;
  vec4 mv = modelViewMatrix * vec4(position, 1.0);
  vDepth = -mv.z;
  gl_Position = projectionMatrix * mv;
}`;
const blockFragment = `
uniform sampler2D atlas; uniform float daylight; uniform float alphaCut; uniform float opacity;
uniform vec3 fogColor; uniform float fogNear; uniform float fogFar;
varying vec2 vUv; varying vec3 vColor; varying vec2 vLight; varying float vDepth;
float curve(float l) { return l / (4.0 - 3.0 * l); }    // LightTexture's brightness curve (no ambient light)
void main() {
  vec4 t = texture2D(atlas, vUv);
  if (t.a < alphaCut) discard;
  float sky = curve(vLight.x) * daylight;
  float blk = curve(vLight.y);
  vec3 light = max(vec3(sky), blk * vec3(1.0, 0.86, 0.66));   // torchlight is warm
  // the brightness option at its default (0.5): LightTexture mixes in 1 - (1 - v)^4
  light = mix(light, 1.0 - pow(1.0 - clamp(light, 0.0, 1.0), vec3(4.0)), 0.5);
  light = max(light, vec3(0.24));   // nothing darker than light level 5
  vec3 c = t.rgb * vColor * light;
  float fog = smoothstep(fogNear, fogFar, vDepth);
  gl_FragColor = vec4(mix(c, fogColor, fog), t.a * opacity);
  
}`;

// ---------------------------------------------------------------- the view

export class WorldView {
  constructor(el, onInfo) {
    this.el = el;
    this.onInfo = onInfo || (() => {});
    this.mode = "eyes";
    this.active = true;
    this.dirty = true;
    this.renderer = new THREE.WebGLRenderer({ antialias: false, powerPreference: "low-power" });
    this.renderer.setPixelRatio(Math.min(1.5, window.devicePixelRatio));
    this.renderer.outputColorSpace = THREE.LinearSRGBColorSpace;   // = write the values as they are
    this.renderer.autoClear = false;
    el.appendChild(this.renderer.domElement);

    this.scene = new THREE.Scene();
    this.bg = new THREE.Color(0x050505);
    this.scene.background = this.bg;
    this.camera = new THREE.PerspectiveCamera(70, 1, 0.05, 300);
    this.sky = new THREE.Mesh(new THREE.SphereGeometry(150, 24, 12), new THREE.ShaderMaterial({
      side: THREE.BackSide, depthWrite: false, fog: false,
      uniforms: { top: { value: new THREE.Color(0x78a7ff) }, horizon: { value: new THREE.Color(0xc0d8ff) } },
      vertexShader: "varying vec3 vDir; void main() { vDir = normalize(position); gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }",
      fragmentShader: "uniform vec3 top; uniform vec3 horizon; varying vec3 vDir; void main() { float t = smoothstep(-0.05, 0.45, vDir.y); gl_FragColor = vec4(mix(horizon, top, t), 1.0); \n\n }",
    }));
    this.sky.renderOrder = -1;
    this.scene.add(this.sky);
    this.handView = new Hand();
    this.controls = new OrbitControls(this.camera, this.renderer.domElement);
    this.controls.enableDamping = true;
    this.controls.enabled = false;
    this.controls.addEventListener("change", () => (this.dirty = true));

    this.atlas = document.createElement("canvas");
    this.atlas.width = this.atlas.height = ATLAS;
    this.atlasCtx = this.atlas.getContext("2d", { willReadFrequently: true });
    this.atlasTex = new THREE.CanvasTexture(this.atlas);
    Object.assign(this.atlasTex, { magFilter: THREE.NearestFilter, minFilter: THREE.NearestFilter, generateMipmaps: false, colorSpace: THREE.NoColorSpace });
    this.tiles = new Map();   // texture -> { idx, kind: 0 opaque / 1 cutout / 2 translucent }

    const uniforms = () => ({
      atlas: { value: this.atlasTex }, daylight: { value: 1 }, alphaCut: { value: 0 }, opacity: { value: 1 },
      fogColor: { value: new THREE.Color(0xc0d8ff) }, fogNear: { value: 20 }, fogFar: { value: 31 },
    });
    const mat = (cut, opacity, transparent) => {
      const m = new THREE.ShaderMaterial({ uniforms: uniforms(), vertexShader: blockVertex, fragmentShader: blockFragment, vertexColors: true, transparent, side: cut ? THREE.DoubleSide : THREE.FrontSide });
      m.uniforms.alphaCut.value = cut;
      m.uniforms.opacity.value = opacity;
      if (transparent) m.depthWrite = false;
      return m;
    };
    this.materials = [mat(0, 1, false), mat(0.5, 1, false), mat(0.02, 0.8, true)];
    this.blockMeshes = [];

    this.entityGroup = new THREE.Group();
    this.scene.add(this.entityGroup);
    this.entities = new Map();   // id -> { obj, target, kind }
    this.entityGeo = new Map();  // model key -> geometry
    this.entityTex = new Map();
    this.itemTex = new Map();

    // the bot as others see it (orbit mode): the player model
    this.self = null;
    this.crack = this.makeCrack();
    this.hud = this.makeHud();
    this.samples = [];

    this.pose = null;
    this.smooth = null;
    this.version = 0;
    this.lastFrame = 0;
    new ResizeObserver(() => { this.resize(); this.dirty = true; }).observe(el);
    this.resize();
    loadData().then(() => { this.ready = true; });
    const loop = (t) => { this.frame(t); requestAnimationFrame(loop); };
    requestAnimationFrame(loop);
  }

  setActive(on) { this.active = on; this.dirty = true; this.hud.root.hidden = !on || this.mode !== "eyes"; }

  resize() {
    const w = this.el.clientWidth || 1, h = this.el.clientHeight || 1;
    this.renderer.setSize(w, h, false);
    this.renderer.domElement.style.width = w + "px";
    this.renderer.domElement.style.height = h + "px";
    this.camera.aspect = w / h;
    this.camera.updateProjectionMatrix();
    this.handView.resize(w / h);
  }

  setMode(mode) {
    this.mode = mode;
    this.controls.enabled = mode === "orbit";
    this.hud.root.hidden = mode !== "eyes";
    if (this.self) this.self.visible = mode === "orbit";
    if (mode === "orbit" && this.smooth) {
      const p = this.smooth;
      this.controls.target.set(p.x, p.y + 1, p.z);
      this.camera.position.set(p.x - 8, p.y + 9, p.z - 8);
      this.controls.update();
    }
    this.dirty = true;
  }

  // ---------------------------------------------------------------- the state feed (4 a second)

  setState(s) {
    // daylight from the time of day (the sun's height, like Level.getSkyDarken: full by day, a fifth at night)
    const t = (s.dayTime % 24000) / 24000;
    const daylight = Math.max(0.2, Math.min(1, Math.cos((t - 0.25) * Math.PI * 2) * 2 + 0.5));
    this.daylight = daylight;
    const meta = data?.meta;
    const skyHex = meta?.colors?.sky ?? 0x78a7ff, fogHex = meta?.colors?.fog ?? 0xc0d8ff;
    let top, horizon;
    if (s.dimension === "the_nether") { top = horizon = new THREE.Color(0x330808); }
    else if (s.dimension === "the_end") { top = horizon = new THREE.Color(0x0b0a10); }
    else {
      top = new THREE.Color(skyHex).multiplyScalar(daylight);
      horizon = new THREE.Color(fogHex).multiplyScalar(daylight);
    }
    this.sky.material.uniforms.top.value.copy(top);
    this.sky.material.uniforms.horizon.value.copy(horizon);
    for (const m of this.materials) {
      m.uniforms.daylight.value = s.dimension === "overworld" ? daylight : 0.35;
      m.uniforms.fogColor.value.copy(horizon);
    }
    if (this.ready) this.syncEntities(s);
    this.syncHud(s);
    this.pose = { x: s.pos.x, y: s.pos.y, z: s.pos.z, eye: s.eye, yaw: s.yaw, pitch: s.pitch };   // when the live feed is not there
    this.dirty = true;
  }

  /** one tick from the live feed (20 a second): kept in a short buffer and played back 100 ms behind, interpolated. */
  pushLive(d) {
    const now = performance.now();
    const est = now - d.t * 50;
    // the tick clock: follow the earliest arrival (the least delayed), drifting a little to stay locked
    this.clock = this.clock == null || d.t < this.lastTick ? est : Math.min(this.clock + 0.5, est);
    this.lastTick = d.t;
    this.samples.push(d);
    if (this.samples.length > 40) this.samples.shift();
    for (const [id, x, y, z, yaw] of d.e || []) {
      const ent = this.entities.get(id);
      if (!ent) continue;
      ent.track = ent.track || [];
      ent.track.push({ t: d.t, x, y, z, yaw });
      if (ent.track.length > 10) ent.track.shift();
    }
    this.handView.update(d, now);
    this.dig = d.dig ? { x: d.dig[0], y: d.dig[1], z: d.dig[2], p: d.dig[3] } : null;
    this.dirty = true;
  }

  /** the bot's pose at a moment in tick time, between the two samples around it. */
  sampleAt(tick) {
    const S = this.samples;
    if (!S.length) return null;
    if (tick <= S[0].t) return S[0];
    for (let i = S.length - 1; i > 0; i--) {
      const a = S[i - 1], b = S[i];
      if (tick >= a.t) {
        if (tick >= b.t) return b;
        const f = (tick - a.t) / (b.t - a.t);
        return { x: lerp(a.x, b.x, f), y: lerp(a.y, b.y, f), z: lerp(a.z, b.z, f), eye: lerp(a.eye, b.eye, f),
          yaw: lerpAngle(a.yaw, b.yaw, f), pitch: lerp(a.pitch, b.pitch, f) };
      }
    }
    return S[S.length - 1];
  }

  // ---------------------------------------------------------------- blocks

  /** a new box of blocks from /api/blocks (or "same"). */
  async setBlocks(d) {
    if (d.same || !d.ready || d.v === this.version || this.building) return;
    // rebuilding the whole mesh freezes the page for a moment: not more than every second, unless the bot has gone somewhere else
    const now = performance.now();
    const far = !this.box || Math.abs(d.origin[0] - this.box.ox) + Math.abs(d.origin[2] - this.box.oz) > 12 || Math.abs(d.origin[1] - this.box.oy) > 8;
    if (this.version && !far && now - (this.lastBuild || 0) < 1000) return;
    this.lastBuild = now;
    this.building = true;
    try {
      await loadData();
      await this.ensureTextures(d.palette);
      await this.build(d);
      this.version = d.v;
      this.dirty = true;
    } finally { this.building = false; }
  }

  async ensureTextures(palette) {
    const want = new Set();
    for (let i = 1; i < palette.length; i++) {
      const [name, props, flags] = palette[i];
      if (flags & 2) { want.add(flags & 4 ? "block/water_still" : "block/lava_still"); continue; }
      for (const m of modelsFor(name, props)) {
        const model = data.models[(m.model || "").replace("minecraft:", "")];
        if (model) for (const e of model.elements) for (const f of Object.values(e.faces)) want.add(f.t);
      }
    }
    let added = false;
    // fetch every new picture at once, then lay them into the atlas in order
    const fresh = [...want].filter((t) => !this.tiles.has(t));
    const pics = await Promise.all(fresh.map((t) => img(texUrl(t))));
    for (let n = 0; n < fresh.length; n++) {
      const t = fresh[n];
      if (this.tiles.has(t) || this.tiles.size >= PER_ROW * PER_ROW) continue;
      const i = pics[n];
      const idx = this.tiles.size;
      const x = (idx % PER_ROW) * TILE, y = Math.floor(idx / PER_ROW) * TILE;
      let kind = 0;
      if (i) {
        this.atlasCtx.clearRect(x, y, TILE, TILE);
        this.atlasCtx.drawImage(i, 0, 0, i.width, i.width, x, y, TILE, TILE);   // animated strips: the first frame
        const px = this.atlasCtx.getImageData(x, y, TILE, TILE).data;
        for (let p = 3; p < px.length; p += 4) {
          if (px[p] === 0) kind = Math.max(kind, 1);
          else if (px[p] < 250) { kind = 2; break; }
        }
      }
      this.tiles.set(t, { idx, kind });
      added = true;
    }
    if (added) this.atlasTex.needsUpdate = true;
  }

  async build(d) {
    const [ox, oy, oz] = d.origin, [sx, sy, sz] = d.size;
    const cells = decode16(d.cells), light = decode8(d.light), pal = d.palette;
    this.curPal = pal;
    const idx = (x, y, z) => (y * sz + z) * sx + x;
    const inside = (x, y, z) => x >= 0 && y >= 0 && z >= 0 && x < sx && y < sy && z < sz;
    const cellAt = (x, y, z) => (inside(x, y, z) ? cells[idx(x, y, z)] : 0);
    const opaque = (x, y, z) => { const c = cellAt(x, y, z); return c !== 0 && (pal[c][2] & 1) === 1; };
    const lightAt = (x, y, z) => (inside(x, y, z) ? light[idx(x, y, z)] : 0xf0);
    this.box = { ox, oy, oz, sx, sy, sz, lightAt };
    const tints = this.tintColors();

    const buckets = [newBucket(), newBucket(), newBucket()];
    const tileUv = (t, uv, rotation) => {
      const tile = this.tiles.get(t);
      if (!tile) return null;
      const u0 = (tile.idx % PER_ROW) * TILE, v0 = Math.floor(tile.idx / PER_ROW) * TILE;
      const e = 0.02;
      const U = (u) => (u0 + Math.min(16 - e, Math.max(e, u))) / ATLAS, V = (v) => 1 - (v0 + Math.min(16 - e, Math.max(e, v))) / ATLAS;
      const c = [[U(uv[0]), V(uv[1])], [U(uv[0]), V(uv[3])], [U(uv[2]), V(uv[3])], [U(uv[2]), V(uv[1])]];
      const r = ((rotation || 0) / 90) % 4;
      return [0, 1, 2, 3].map((k) => c[(k + r) % 4]);
    };
    // smooth light and ambient occlusion at a corner of a face on the block's side
    const corner = (bx, by, bz, n, p) => {
      const cx = bx + n[0], cy = by + n[1], cz = bz + n[2];
      const axes = [[1, 0, 0], [0, 1, 0], [0, 0, 1]].filter((a) => a[0] * n[0] + a[1] * n[1] + a[2] * n[2] === 0);
      const s = axes.map((a) => ((p[0] * a[0] + p[1] * a[1] + p[2] * a[2]) > 8 ? 1 : -1));
      const a1 = [axes[0][0] * s[0], axes[0][1] * s[0], axes[0][2] * s[0]];
      const a2 = [axes[1][0] * s[1], axes[1][1] * s[1], axes[1][2] * s[1]];
      const side1 = opaque(cx + a1[0], cy + a1[1], cz + a1[2]), side2 = opaque(cx + a2[0], cy + a2[1], cz + a2[2]);
      const cornerO = opaque(cx + a1[0] + a2[0], cy + a1[1] + a2[1], cz + a1[2] + a2[2]);
      const ao = side1 && side2 ? 0 : 3 - (side1 + side2 + cornerO);
      let sky = 0, blk = 0, n2 = 0;
      const sample = (x, y, z) => { if (opaque(x, y, z)) return; const l = lightAt(x, y, z); sky += l >> 4; blk += l & 15; n2++; };
      sample(cx, cy, cz);
      if (!side1) sample(cx + a1[0], cy + a1[1], cz + a1[2]);
      if (!side2) sample(cx + a2[0], cy + a2[1], cz + a2[2]);
      if (!(side1 && side2) && !cornerO) sample(cx + a1[0] + a2[0], cy + a1[1] + a2[1], cz + a1[2] + a2[2]);
      if (!n2) { const l = lightAt(cx, cy, cz); sky = l >> 4; blk = l & 15; n2 = 1; }
      return [sky / n2 / 15, blk / n2 / 15, [0.5, 0.7, 0.85, 1][ao]];
    };

    let faces = 0;
    const chests = [];
    let t0 = performance.now();
    for (let y = 0; y < sy; y++)
      for (let z = 0; z < sz; z++) {
        // the page must keep drawing while a box is meshed (the whole page froze for 0.7 s): hand control back every 12 ms, once a frame
        if (performance.now() - t0 > 12) { await new Promise((r) => requestAnimationFrame(() => r())); t0 = performance.now(); }
        for (let x = 0; x < sx; x++) {
          const id = cells[idx(x, y, z)];
          if (!id) continue;
          const [name, props, flags] = pal[id];
          if (flags & 2) { faces += this.fluid(buckets[2], x, y, z, ox, oy, oz, name, props, flags, cellAt, opaque, lightAt, tileUv, tints); continue; }
          if (name.endsWith("chest")) { chests.push({ x: ox + x, y: oy + y, z: oz + z, props, name, l: lightAt(x, y, z) }); continue; }
          const tintList = data.states[name]?.tints || [];
          for (const m of modelsFor(name, props)) {
            const model = data.models[(m.model || "").replace("minecraft:", "")];
            if (!model) continue;
            const rx = m.x || 0, ry = m.y || 0;
            for (const e of model.elements) {
              for (const [dirName, f] of Object.entries(e.faces)) {
                const dir = rotDir(dirName, rx, ry);
                if (f.cullface) {
                  const cd = DIRS[rotDir(f.cullface, rx, ry)];
                  if (opaque(x + cd[0], y + cd[1], z + cd[2])) continue;
                }
                const tile = this.tiles.get(f.t);
                if (!tile) continue;
                const corners = faceCorners(dirName, e.from, e.to).map((p) => rotY(rotX(elementRotate(p, e.rotation), rx), ry));
                const uv = tileUv(f.t, f.uv || defaultUv(dirName, e.from, e.to), f.rotation);
                const tint = f.tintindex != null ? tints(tintList[f.tintindex]) : null;
                const shade = e.shade === false ? 1 : SHADE[dir];
                const n = DIRS[dir];
                // on the block's side: smooth light from the neighbours; inside the block: the light of its own cell
                const onSide = corners.every((p) => (n[0] ? p[0] === (n[0] > 0 ? 16 : 0) : true) && (n[1] ? p[1] === (n[1] > 0 ? 16 : 0) : true) && (n[2] ? p[2] === (n[2] > 0 ? 16 : 0) : true));
                const own = lightAt(x, y, z), above = lightAt(x + n[0], y + n[1], z + n[2]);
                const flat = [Math.max(own >> 4, above >> 4) / 15, Math.max(own & 15, above & 15) / 15, 1];
                const b = buckets[tile.kind], base = b.pos.length / 3;
                for (let k = 0; k < 4; k++) {
                  const p = corners[k];
                  const [ls, lb, ao] = onSide && model.ao !== false ? corner(x, y, z, n, p) : flat;
                  b.pos.push(ox + x + p[0] / 16, oy + y + p[1] / 16, oz + z + p[2] / 16);
                  b.uv.push(uv[k][0], uv[k][1]);
                  const c = shade * ao;
                  b.col.push(c * (tint ? tint[0] : 1), c * (tint ? tint[1] : 1), c * (tint ? tint[2] : 1));
                  b.light.push(ls, lb);
                }
                b.idx.push(base, base + 1, base + 2, base, base + 2, base + 3);
                faces++;
              }
            }
          }
        }
      }
    // swap in the new meshes only now: the old ones stay on screen while the new box is made
    for (const m of this.blockMeshes) { this.scene.remove(m); m.geometry.dispose(); }
    this.blockMeshes = [];
    this.chests = chests;
    buckets.forEach((b, i) => {
      if (!b.idx.length) return;
      const g = new THREE.BufferGeometry();
      g.setAttribute("position", new THREE.Float32BufferAttribute(b.pos, 3));
      g.setAttribute("uv", new THREE.Float32BufferAttribute(b.uv, 2));
      g.setAttribute("color", new THREE.Float32BufferAttribute(b.col, 3));
      g.setAttribute("light", new THREE.Float32BufferAttribute(b.light, 2));
      g.setIndex(b.idx);
      const mesh = new THREE.Mesh(g, this.materials[i]);
      mesh.renderOrder = i;
      mesh.matrixAutoUpdate = false;
      this.scene.add(mesh);
      this.blockMeshes.push(mesh);
    });
    this.syncChests();
    this.onInfo(`${faces.toLocaleString()} faces`);
  }

  /** water and lava: the surface at the fluid's height, faces only where nothing hides them. */
  fluid(b, x, y, z, ox, oy, oz, name, props, flags, cellAt, opaque, lightAt, tileUv, tints) {
    const water = (flags & 4) !== 0;
    const level = Number(parseProps(props).level || 0);
    const above = cellAt(x, y + 1, z);
    const height = above && (this.palFlags(above) & 6) === (flags & 6) ? 16 : level >= 8 ? 16 : ((8 - level) / 9) * 16;
    const t = water ? "block/water_still" : "block/lava_still";
    const tint = water ? tints("water") : null;
    let n = 0;
    for (const [dirName, d] of Object.entries(DIRS)) {
      const nb = cellAt(x + d[0], y + d[1], z + d[2]);
      if (opaque(x + d[0], y + d[1], z + d[2])) continue;
      if (nb && (this.palFlags(nb) & 6) === (flags & 6)) continue;   // more of the same fluid: no face between
      const corners = faceCorners(dirName, [0, 0, 0], [16, height, 16]);
      const uv = tileUv(t, [0, 0, 16, 16], 0);
      if (!uv) return n;
      const base = b.pos.length / 3, l = lightAt(x + d[0], y + d[1], z + d[2]) | 0, own = lightAt(x, y, z);
      for (let k = 0; k < 4; k++) {
        const p = corners[k];
        b.pos.push(ox + x + p[0] / 16, oy + y + p[1] / 16, oz + z + p[2] / 16);
        b.uv.push(uv[k][0], uv[k][1]);
        const s = SHADE[dirName];
        b.col.push(s * (tint ? tint[0] : 1), s * (tint ? tint[1] : 1), s * (tint ? tint[2] : 1));
        b.light.push(Math.max(l >> 4, own >> 4) / 15, water ? Math.max(l & 15, own & 15) / 15 : 1);
      }
      b.idx.push(base, base + 1, base + 2, base, base + 2, base + 3);
      n++;
    }
    return n;
  }

  palFlags(c) { return this.curPal ? this.curPal[c][2] : 0; }

  tintColors() {
    const colors = data.meta.colors;
    return (tint) => {
      if (tint == null) return null;
      const v = typeof tint === "number" ? tint : colors[tint];
      if (v == null) return null;
      return [((v >> 16) & 255) / 255, ((v >> 8) & 255) / 255, (v & 255) / 255];
    };
  }

  // ---------------------------------------------------------------- chests and mobs (entity models)

  entityGeometry(key) {
    if (this.entityGeo.has(key)) return this.entityGeo.get(key);
    const m = data.entities[key];
    let g = null;
    if (m) {
      const pos = [], uv = [], index = [];
      for (const q of m.quads) {
        const base = pos.length / 3;
        for (let k = 0; k < 4; k++) {
          pos.push(q[k * 5] / 16, q[k * 5 + 1] / 16, q[k * 5 + 2] / 16);
          uv.push(q[k * 5 + 3], 1 - q[k * 5 + 4]);
        }
        index.push(base, base + 1, base + 2, base, base + 2, base + 3);
      }
      g = new THREE.BufferGeometry();
      g.setAttribute("position", new THREE.Float32BufferAttribute(pos, 3));
      g.setAttribute("uv", new THREE.Float32BufferAttribute(uv, 2));
      g.setIndex(index);
    }
    this.entityGeo.set(key, g);
    return g;
  }

  entityTexture(path) {
    if (!this.entityTex.has(path)) {
      const t = new THREE.TextureLoader().load(texUrl(path), () => (this.dirty = true));
      Object.assign(t, { magFilter: THREE.NearestFilter, minFilter: THREE.NearestFilter, colorSpace: THREE.NoColorSpace });
      this.entityTex.set(path, t);
    }
    return this.entityTex.get(path);
  }

  /** a mob's mesh: its entity model with its texture, or a plain box of its size when the game has none we know. */
  makeMob(e) {
    const type = e.type, key = (e.baby && data.entities[`${type}_baby:main`]) ? `${type}_baby:main` : `${type}:main`;
    const geo = this.entityGeometry(key), tex = data.entityTex[type] || data.entityTex[type.replace(/_baby$/, "")];
    if (geo && tex) {
      const mat = new THREE.MeshBasicMaterial({ map: this.entityTexture(tex), alphaTest: 0.1, side: THREE.DoubleSide });
      const mesh = new THREE.Mesh(geo, mat);
      // LivingEntityRenderer: scale(-1, -1, 1), then down 1.501 (the models are built upside down, in pixels)
      mesh.scale.set(-1, -1, 1);
      mesh.position.y = 1.501;
      const g = new THREE.Group();
      g.add(mesh);
      g.userData.mat = mat;
      return g;
    }
    const box = new THREE.Mesh(new THREE.BoxGeometry(e.w, e.h, e.w), new THREE.MeshBasicMaterial({ color: 0x8a8a8a }));
    box.position.y = e.h / 2;
    const g = new THREE.Group();
    g.add(box);
    g.userData.mat = box.material;
    g.userData.geo = box.geometry;   // (its own: freed with it; the model geometries are shared and kept)
    return g;
  }

  makeItem(e) {
    const sprite = new THREE.Sprite(new THREE.SpriteMaterial({ transparent: true, alphaTest: 0.1 }));
    sprite.scale.set(0.35, 0.35, 0.35);
    itemIcon(e.item).then((url) => {
      if (!url) return;
      let t = this.itemTex.get(url);
      if (!t) {
        t = new THREE.TextureLoader().load(url, () => (this.dirty = true));
        Object.assign(t, { magFilter: THREE.NearestFilter, minFilter: THREE.NearestFilter, colorSpace: THREE.NoColorSpace });
        this.itemTex.set(url, t);
      }
      sprite.material.map = t;
      sprite.material.needsUpdate = true;
    });
    const g = new THREE.Group();
    g.add(sprite);
    g.userData.sprite = sprite;
    g.userData.mat = sprite.material;
    return g;
  }

  syncEntities(s) {
    const seen = new Set();
    for (const e of s.entities || []) {
      seen.add(e.id);
      let ent = this.entities.get(e.id);
      if (!ent) {
        const obj = e.item ? this.makeItem(e) : this.makeMob(e);
        obj.position.set(e.x, e.y, e.z);
        this.entityGroup.add(obj);
        ent = { obj, item: !!e.item, yaw: e.yaw, born: performance.now() };
        this.entities.set(e.id, ent);
      }
      ent.target = e;
    }
    for (const [id, ent] of this.entities) {
      if (seen.has(id)) continue;
      this.entityGroup.remove(ent.obj);
      // its material (and a box's geometry) are its own: free them, or a long session fills the GPU with dead mobs.
      // textures are shared (cached by path), so they stay
      ent.obj.userData.mat?.dispose();
      ent.obj.userData.geo?.dispose();
      this.entities.delete(id);
    }
    // the bot itself, for orbit mode
    if (!this.self) {
      this.self = this.makeMob({ type: "player", w: 0.6, h: 1.8 });
      this.self.visible = this.mode === "orbit";
      this.scene.add(this.self);
    }
  }

  syncChests() {
    if (this.chestGroup) {
      this.scene.remove(this.chestGroup);
      // one material per chest (its light), the geometry and texture shared: free the materials
      this.chestGroup.traverse((o) => { if (o.isMesh) o.material.dispose(); });
    }
    this.chestGroup = new THREE.Group();
    const geo = this.entityGeometry("chest:main");
    if (!geo) return;
    const tex = this.entityTexture("entity/chest/normal");
    for (const c of this.chests || []) {
      const facing = parseProps(c.props).facing || "south";
      const mat = new THREE.MeshBasicMaterial({ map: tex, side: THREE.DoubleSide });
      const b = this.lightToBrightness(c.l);
      mat.color.setRGB(b, b, b);
      const mesh = new THREE.Mesh(geo, mat);
      // ChestRenderer: about the block centre, turned to face where the chest faces (the model's lock is on +z)
      const pivot = new THREE.Group();
      pivot.position.set(c.x + 0.5, c.y, c.z + 0.5);
      pivot.rotation.y = { south: 0, west: -Math.PI / 2, north: Math.PI, east: Math.PI / 2 }[facing] ?? 0;
      mesh.position.set(-0.5, 0, -0.5);
      pivot.add(mesh);
      this.chestGroup.add(pivot);
    }
    this.scene.add(this.chestGroup);
  }

  lightToBrightness(l) {
    const curve = (v) => v / (4 - 3 * v);
    const sky = curve((l >> 4) / 15) * (this.daylight ?? 1), blk = curve((l & 15) / 15);
    const v = Math.min(1, Math.max(sky, blk));
    return Math.max(0.24, v + (1 - Math.pow(1 - v, 4) - v) * 0.5);   // the default brightness option, as in the shader
  }

  lightAtWorld(x, y, z) {
    const b = this.box;
    if (!b) return 0xf0;
    return b.lightAt(Math.floor(x) - b.ox, Math.floor(y) - b.oy, Math.floor(z) - b.oz);
  }

  // ---------------------------------------------------------------- the HUD (crosshair, hotbar, hearts, food) and the crack

  /** the game's HUD over the first person view, drawn with its own sprites at the game's GUI scale. */
  makeHud() {
    const root = document.createElement("div");
    root.className = "mchud";
    root.innerHTML = `<img class="cross" src="${texUrl("gui/sprites/hud/crosshair")}" alt="">
      <div class="bar"><div class="rows"><div class="hearts"></div><div class="food"></div></div>
      <img class="xp" src="${texUrl("gui/sprites/hud/experience_bar_background")}" alt="">
      <div class="hotbar"><img src="${texUrl("gui/sprites/hud/hotbar")}" alt=""><img class="sel" src="${texUrl("gui/sprites/hud/hotbar_selection")}" alt=""><div class="items"></div></div></div>`;
    this.el.parentElement.appendChild(root);
    return { root, sig: "" };
  }

  syncHud(s) {
    const hb = s.inventory?.hotbar || [];
    const sig = JSON.stringify([hb.map((x) => x.name + x.count), s.selected, Math.round(s.health), s.food]);
    if (sig === this.hud.sig) return;
    this.hud.sig = sig;
    const r = this.hud.root;
    r.querySelector(".sel").style.left = `calc(var(--px) * (${s.selected * 20} - 1))`;
    const icons = (v, full, half, empty) => {
      let h = "";
      for (let i = 0; i < 10; i++) {
        const n = Math.round(v) - i * 2, top = n >= 2 ? full : n === 1 ? half : null;
        h += `<span><img src="${texUrl("gui/sprites/hud/" + empty)}" alt="">${top ? `<img src="${texUrl("gui/sprites/hud/" + top)}" alt="">` : ""}</span>`;
      }
      return h;
    };
    r.querySelector(".hearts").innerHTML = icons(s.health, "heart/full", "heart/half", "heart/container");
    r.querySelector(".food").innerHTML = icons(s.food, "food_full", "food_half", "food_empty");
    Promise.all(hb.map((it) => (it.name ? itemIcon(it.name) : null))).then((urls) => {
      r.querySelector(".items").innerHTML = hb.map((it, i) => `<span style="left:calc(var(--px) * ${3 + i * 20})">${urls[i] ? `<img src="${urls[i]}" alt="">` : ""}${it.count > 1 ? `<b>${it.count}</b>` : ""}</span>`).join("");
    });
  }

  makeCrack() {
    const mats = [];
    for (let i = 0; i < 10; i++) {
      const t = new THREE.TextureLoader().load(texUrl(`block/destroy_stage_${i}`));
      Object.assign(t, { magFilter: THREE.NearestFilter, minFilter: THREE.NearestFilter, colorSpace: THREE.NoColorSpace });
      mats.push(new THREE.MeshBasicMaterial({ map: t, transparent: true, depthWrite: false, polygonOffset: true, polygonOffsetFactor: -2, polygonOffsetUnits: -2 }));
    }
    const mesh = new THREE.Mesh(new THREE.BoxGeometry(1.002, 1.002, 1.002), mats[0]);
    mesh.visible = false;
    mesh.renderOrder = 5;
    this.scene.add(mesh);
    return { mesh, mats };
  }

  // ---------------------------------------------------------------- the frame

  frame(t) {
    if (!this.active || document.hidden) return;
    const moving = this.updatePose(t);
    const handBusy = this.mode === "eyes" && this.handView.current && (t - this.handView.swingStart < 400 || (this.handView.equipStart && t - this.handView.equipStart < 400));
    if (!moving && !this.dirty && !handBusy && this.mode !== "orbit" && this.entities.size === 0 && !this.dig) return;
    if (t - this.lastFrame < 1000 / 60 - 2) return;
    this.lastFrame = t;
    this.dirty = false;

    // mobs glide to where they are; items bob and spin
    for (const ent of this.entities.values()) {
      const e = ent.target;
      if (!e) continue;
      const o = ent.obj;
      const at = ent.track && this.renderTick != null ? trackAt(ent.track, this.renderTick) : null;
      if (at) { o.position.set(at.x, at.y, at.z); e.yaw = at.yaw; }
      else { o.position.x += (e.x - o.position.x) * 0.25; o.position.y += (e.y - o.position.y) * 0.25; o.position.z += (e.z - o.position.z) * 0.25; }
      if (ent.item) {
        o.userData.sprite.position.y = 0.25 + Math.sin((t - ent.born) / 400) * 0.08;
      } else {
        const dy = ((e.yaw - ent.yaw + 540) % 360) - 180;
        ent.yaw += dy * 0.25;
        o.rotation.y = ((180 - ent.yaw) * Math.PI) / 180;
      }
      const b = this.lightToBrightness(this.lightAtWorld(o.position.x, o.position.y + 0.5, o.position.z));
      o.userData.mat.color.setRGB(b, b, b);
    }
    if (this.self && this.smooth) {
      this.self.position.set(this.smooth.x, this.smooth.y, this.smooth.z);
      this.self.rotation.y = ((180 - this.smooth.yaw) * Math.PI) / 180;
      const b = this.lightToBrightness(this.lightAtWorld(this.smooth.x, this.smooth.y + 0.5, this.smooth.z));
      this.self.userData.mat.color.setRGB(b, b, b);
    }

    const c = this.crack;
    if (this.dig) {
      c.mesh.visible = true;
      c.mesh.position.set(this.dig.x + 0.5, this.dig.y + 0.5, this.dig.z + 0.5);
      c.mesh.material = c.mats[Math.min(9, Math.floor(this.dig.p * 10))];
    } else c.mesh.visible = false;

    if (this.mode === "orbit") this.controls.update();
    this.sky.position.copy(this.camera.position);
    this.renderer.clear();
    this.renderer.render(this.scene, this.camera);
    if (this.mode === "eyes" && this.smooth) {
      // the hand: its own scene over the world, lit by the light where the eyes are
      this.handView.brightness = this.lightToBrightness(this.lightAtWorld(this.smooth.x, this.smooth.eye, this.smooth.z));
      this.handView.frame(t);
      this.renderer.clearDepth();
      this.renderer.render(this.handView.scene, this.handView.camera);
    }
  }

  /** the camera at the bot's interpolated pose. true while it moved since the last frame. */
  updatePose(now) {
    let p = null;
    if (this.samples.length && this.clock != null) {
      this.renderTick = (now - this.clock) / 50 - (["localhost", "127.0.0.1"].includes(location.hostname) ? 2 : 6);   // 100 ms behind on the LAN, 300 ms over the internet (jitter): always between two samples
      p = this.sampleAt(this.renderTick);
    } else if (this.pose) p = this.pose;
    if (!p) return false;
    const prev = this.smooth;
    this.smooth = { ...p };
    const s = this.smooth;
    const moving = !prev || Math.abs(prev.x - s.x) + Math.abs(prev.y - s.y) + Math.abs(prev.z - s.z) + Math.abs(prev.eye - s.eye) > 0.0005
      || Math.abs(prev.yaw - s.yaw) + Math.abs(prev.pitch - s.pitch) > 0.01;
    if (this.mode === "eyes") {
      // the game's look: yaw 0 faces +z (south), yaw 90 faces -x; pitch down is positive
      const yaw = (s.yaw * Math.PI) / 180, pitch = (s.pitch * Math.PI) / 180;
      this.camera.position.set(s.x, s.eye, s.z);
      this.camera.lookAt(s.x - Math.sin(yaw) * Math.cos(pitch), s.eye - Math.sin(pitch), s.z + Math.cos(yaw) * Math.cos(pitch));
    } else if (moving) {
      this.controls.target.set(s.x, s.y + 1, s.z);
    }
    return moving;
  }
}


function newBucket() { return { pos: [], uv: [], col: [], light: [], idx: [] }; }
function decode16(b64) {
  const raw = atob(b64), out = new Uint16Array(raw.length / 2);
  for (let i = 0; i < out.length; i++) out[i] = raw.charCodeAt(2 * i) | (raw.charCodeAt(2 * i + 1) << 8);
  return out;
}
function decode8(b64) {
  const raw = atob(b64), out = new Uint8Array(raw.length);
  for (let i = 0; i < out.length; i++) out[i] = raw.charCodeAt(i);
  return out;
}

function lerp(a, b, f) { return a + (b - a) * f; }
function lerpAngle(a, b, f) { return a + ((((b - a) % 360) + 540) % 360 - 180) * f; }
function trackAt(track, tick) {
  if (!track.length) return null;
  if (tick <= track[0].t) return track[0];
  for (let i = track.length - 1; i > 0; i--) {
    const a = track[i - 1], b = track[i];
    if (tick >= a.t) {
      if (tick >= b.t) return b;
      const f = (tick - a.t) / (b.t - a.t);
      return { x: lerp(a.x, b.x, f), y: lerp(a.y, b.y, f), z: lerp(a.z, b.z, f), yaw: lerpAngle(a.yaw, b.yaw, f) };
    }
  }
  return track[track.length - 1];
}
