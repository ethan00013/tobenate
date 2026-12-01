// the first person hand, as the game draws it (FirstPersonHandsAndItemsRenderer): the held item, or the bare arm, in
// its own scene over the world, with the game's arm / item transforms, its swing and the equip dip when the item
// changes. flat items are extruded from their sprite like ItemModelGenerator does; block items are their block model.
import * as THREE from "three";
import { img, texUrl, load as loadMeta } from "./mc.js";

const SWING_TICKS = 6;   // LivingEntity.getCurrentSwingDuration with no haste
const D = THREE.MathUtils.degToRad;

export class Hand {
  constructor() {
    this.scene = new THREE.Scene();
    this.camera = new THREE.PerspectiveCamera(70, 1, 0.05, 10);   // the hand always uses fov 70
    this.root = new THREE.Group();
    this.scene.add(this.root);
    this.held = undefined;
    this.swingStart = -1e9;
    this.lastSwings = null;
    this.equip = 0;          // 0 raised, 1 fully down (inverseArmHeight)
    this.brightness = 1;
    this.cache = new Map();
  }

  resize(aspect) { this.camera.aspect = aspect; this.camera.updateProjectionMatrix(); }

  /** from the live feed: what is held, the swing counter, digging. tick time in ms. */
  update(sample, nowMs) {
    if (this.lastSwings != null && sample.swings !== this.lastSwings) this.swingStart = nowMs;
    // digging swings without a counter change on our side: keep swinging while a block is being broken
    if (sample.dig && nowMs - this.swingStart > SWING_TICKS * 50) this.swingStart = nowMs;
    this.lastSwings = sample.swings;
    if (sample.held !== this.held) {
      this.held = sample.held;
      this.equipStart = nowMs;
      this.build(sample.held);
    }
  }

  async build(name) {
    const key = name || "";
    let obj = this.cache.get(key);
    if (!obj) {
      obj = name ? await this.itemMesh(name) : await this.armMesh();
      this.cache.set(key, obj);
    }
    if (this.held !== name) return;
    this.root.clear();
    if (obj) this.root.add(obj.group);
    this.current = obj;
  }

  // ---------------------------------------------------------------- the meshes

  /** the default skin's right arm: PlayerModel's cube (-3, -2, -2) 4 x 12 x 4 at texture 40, 16, posed at -5, 2, 0. */
  async armMesh() {
    const tex = await texture(texUrl("entity/player/wide/steve"));
    const geo = cube(40, 16, -3, -2, -2, 4, 12, 4, 64, 64);
    const mat = new THREE.MeshBasicMaterial({ map: tex, alphaTest: 0.1, side: THREE.DoubleSide });
    const mesh = new THREE.Mesh(geo, mat);
    const part = new THREE.Group();   // the part's resting pose, then AvatarRenderer.renderHand's zRot
    part.position.set(-5 / 16, 2 / 16, 0);
    part.rotation.z = 0.1;
    mesh.scale.setScalar(1 / 16);
    part.add(mesh);
    const group = new THREE.Group();
    group.add(part);
    return { group, kind: "arm", mats: [mat] };
  }

  async itemMesh(name) {
    const meta = await loadMeta();
    const it = meta.items[name];
    if (!it) return null;
    const fp = it.fp || { rotation: [0, -90, 25], translation: [1.13, 3.2, 1.13], scale: [0.68, 0.68, 0.68] };
    let model, mats;
    if (it.tex) [model, mats] = await extruded(it.tex);
    else [model, mats] = await blockCube(meta, it.block);
    if (!model) return null;
    // ItemTransform.apply: translate (pixels), rotate (x, y, z degrees), scale; then the model centred on 0
    const display = new THREE.Group();
    display.position.set(fp.translation?.[0] / 16 || 0, fp.translation?.[1] / 16 || 0, fp.translation?.[2] / 16 || 0);
    display.quaternion.setFromEuler(new THREE.Euler(D(fp.rotation?.[0] || 0), D(fp.rotation?.[1] || 0), D(fp.rotation?.[2] || 0), "XYZ"));
    display.scale.set(...(fp.scale || [1, 1, 1]));
    model.position.set(-0.5, -0.5, -0.5);
    display.add(model);
    const group = new THREE.Group();
    group.add(display);
    return { group, kind: "item", mats };
  }

  // ---------------------------------------------------------------- the pose each frame

  frame(nowMs) {
    if (!this.current) return;
    const a = Math.min(1, (nowMs - this.swingStart) / (SWING_TICKS * 50));
    const attack = a >= 1 ? 0 : a;
    // the equip dip: down and back up over a few ticks when the item changes
    const e = this.equipStart ? Math.min(1, (nowMs - this.equipStart) / 300) : 1;
    const h = e < 0.5 ? e * 2 : (1 - e) * 2;
    const m = new THREE.Matrix4(), s = Math.sqrt(attack), PI = Math.PI;
    const T = (x, y, z) => m.multiply(new THREE.Matrix4().makeTranslation(x, y, z));
    const R = (axis, deg) => m.multiply(new THREE.Matrix4().makeRotationAxis(axis, D(deg)));
    const X = new THREE.Vector3(1, 0, 0), Y = new THREE.Vector3(0, 1, 0), Z = new THREE.Vector3(0, 0, 1);
    if (this.current.kind === "arm") {
      // renderPlayerArm
      T(-0.3 * Math.sin(s * PI) + 0.64, 0.4 * Math.sin(s * PI * 2) - 0.6 - h * 0.6, -0.4 * Math.sin(attack * PI) - 0.72);
      R(Y, 45);
      R(Y, Math.sin(s * PI) * 70);
      R(Z, Math.sin(attack * attack * PI) * -20);
      T(-1, 3.6, 3.5);
      R(Z, 120);
      R(X, 200);
      R(Y, -135);
      T(5.6, 0, 0);
    } else {
      // applyItemArmTransform, then swingArm (its translation and applyItemArmAttackTransform)
      T(0.56, -0.52 - h * 0.6, -0.72);
      T(-0.4 * Math.sin(s * PI), 0.2 * Math.sin(s * PI * 2), -0.2 * Math.sin(attack * PI));
      R(Y, 45 + Math.sin(attack * attack * PI) * -20);
      R(Z, Math.sin(s * PI) * -20);
      R(X, Math.sin(s * PI) * -80);
      R(Y, -45);
    }
    this.root.matrixAutoUpdate = false;
    this.root.matrix.copy(m);
    for (const mat of this.current.mats) mat.color.setScalar(this.brightness);
  }
}

// ---------------------------------------------------------------- helpers

const textures = new Map();
async function texture(url) {
  if (textures.has(url)) return textures.get(url);
  const t = new THREE.TextureLoader().loadAsync(url).then((tx) => {
    Object.assign(tx, { magFilter: THREE.NearestFilter, minFilter: THREE.NearestFilter, colorSpace: THREE.NoColorSpace, generateMipmaps: false });
    return tx;
  });
  textures.set(url, t);
  return t;
}

/** a ModelPart.Cube: the game's box unwrap (down, up, west, north, east, south), in pixels. */
function cube(u, v, x0, y0, z0, w, h, d, tw, th) {
  const x1 = x0 + w, y1 = y0 + h, z1 = z0 + d;
  const t0 = [x0, y0, z0], t1 = [x1, y0, z0], t2 = [x1, y1, z0], t3 = [x0, y1, z0];
  const l0 = [x0, y0, z1], l1 = [x1, y0, z1], l2 = [x1, y1, z1], l3 = [x0, y1, z1];
  const u0 = u, u1 = u + d, u2 = u + d + w, u22 = u + d + w + w, u3 = u + d + w + d, u4 = u + d + w + d + w;
  const v0 = v, v1 = v + d, v2 = v + d + h;
  const polys = [
    [[l1, l0, t0, t1], u1, v0, u2, v1], [[t2, t3, l3, l2], u2, v1, u22, v0], [[t0, l0, l3, t3], u0, v1, u1, v2],
    [[t1, t0, t3, t2], u1, v1, u2, v2], [[l1, t1, t2, l2], u2, v1, u3, v2], [[l0, l1, l2, l3], u3, v1, u4, v2],
  ];
  const pos = [], uv = [], idx = [];
  for (const [vs, a, b, c, dd] of polys) {
    // ModelPart.Polygon: corners get (u2, v1), (u1, v1), (u1, v2), (u2, v2)
    const uvs = [[c, b], [a, b], [a, dd], [c, dd]];
    const base = pos.length / 3;
    for (let k = 0; k < 4; k++) { pos.push(...vs[k]); uv.push(uvs[k][0] / tw, 1 - uvs[k][1] / th); }
    idx.push(base, base + 1, base + 2, base, base + 2, base + 3);
  }
  const g = new THREE.BufferGeometry();
  g.setAttribute("position", new THREE.Float32BufferAttribute(pos, 3));
  g.setAttribute("uv", new THREE.Float32BufferAttribute(uv, 2));
  g.setIndex(idx);
  return g;
}

/** an item sprite made solid like ItemModelGenerator: front and back, and a one pixel edge around every opaque pixel. */
async function extruded(texPath) {
  const image = await img(texUrl(texPath));
  if (!image) return [null, []];
  const W = image.width, H = image.width;   // animated strips: the first frame
  const cv = document.createElement("canvas");
  cv.width = W; cv.height = H;
  const g = cv.getContext("2d");
  g.drawImage(image, 0, 0, W, H, 0, 0, W, H);
  const px = g.getImageData(0, 0, W, H).data;
  const solid = (x, y) => x >= 0 && y >= 0 && x < W && y < H && px[(y * W + x) * 4 + 3] > 0;
  const tex = new THREE.CanvasTexture(cv);
  Object.assign(tex, { magFilter: THREE.NearestFilter, minFilter: THREE.NearestFilter, colorSpace: THREE.NoColorSpace, generateMipmaps: false });
  const pos = [], uv = [], col = [], idx = [];
  const z0 = 7.5 / 16, z1 = 8.5 / 16, sx = 1 / W, sy = 1 / H;
  const quad = (corners, uvs, shade) => {
    const base = pos.length / 3;
    for (let k = 0; k < 4; k++) { pos.push(...corners[k]); uv.push(...uvs[k]); col.push(shade, shade, shade); }
    idx.push(base, base + 1, base + 2, base, base + 2, base + 3);
  };
  // front (south, +z) and back
  quad([[0, 1, z1], [0, 0, z1], [1, 0, z1], [1, 1, z1]], [[0, 1], [0, 0], [1, 0], [1, 1]], 1);
  quad([[1, 1, z0], [1, 0, z0], [0, 0, z0], [0, 1, z0]], [[1, 1], [1, 0], [0, 0], [0, 1]], 0.8);
  for (let y = 0; y < H; y++)
    for (let x = 0; x < W; x++) {
      if (!solid(x, y)) continue;
      const X0 = x * sx, X1 = (x + 1) * sx, Y1 = 1 - y * sy, Y0 = 1 - (y + 1) * sy;
      const pu = (x + 0.5) / W, pv = 1 - (y + 0.5) / H, p = [[pu, pv], [pu, pv], [pu, pv], [pu, pv]];
      if (!solid(x, y - 1)) quad([[X0, Y1, z0], [X0, Y1, z1], [X1, Y1, z1], [X1, Y1, z0]], p, 1);
      if (!solid(x, y + 1)) quad([[X0, Y0, z1], [X0, Y0, z0], [X1, Y0, z0], [X1, Y0, z1]], p, 0.5);
      if (!solid(x - 1, y)) quad([[X0, Y1, z0], [X0, Y0, z0], [X0, Y0, z1], [X0, Y1, z1]], p, 0.6);
      if (!solid(x + 1, y)) quad([[X1, Y1, z1], [X1, Y0, z1], [X1, Y0, z0], [X1, Y1, z0]], p, 0.6);
    }
  const geo = new THREE.BufferGeometry();
  geo.setAttribute("position", new THREE.Float32BufferAttribute(pos, 3));
  geo.setAttribute("uv", new THREE.Float32BufferAttribute(uv, 2));
  geo.setAttribute("color", new THREE.Float32BufferAttribute(col, 3));
  geo.setIndex(idx);
  const mat = new THREE.MeshBasicMaterial({ map: tex, alphaTest: 0.1, vertexColors: true, side: THREE.DoubleSide });
  return [new THREE.Mesh(geo, mat), [mat]];
}

/** a block item: its block's faces on a unit cube, shaded like the game shades a held block. */
async function blockCube(meta, block) {
  const f = meta.blocks[block];
  if (!f) return [null, []];
  const { drawFace } = await import("./mc.js");
  const faceTex = async (layers) => {
    const cv = document.createElement("canvas");
    cv.width = cv.height = 16;
    await drawFace(cv.getContext("2d"), layers, 0, 0, 16);
    const t = new THREE.CanvasTexture(cv);
    Object.assign(t, { magFilter: THREE.NearestFilter, minFilter: THREE.NearestFilter, colorSpace: THREE.NoColorSpace, generateMipmaps: false });
    return t;
  };
  const [up, down, side] = await Promise.all([faceTex(f.up), faceTex(f.down), faceTex(f.side)]);
  // three's box order: +x, -x, +y, -y, +z, -z
  const shade = [0.6, 0.6, 1, 0.5, 0.8, 0.8];
  const mats = [side, side, up, down, side, side].map((t, i) => {
    const m = new THREE.MeshBasicMaterial({ map: t, alphaTest: 0.1 });
    m.userData.shade = shade[i];
    return m;
  });
  const geo = new THREE.BoxGeometry(1, 1, 1);
  geo.translate(0.5, 0.5, 0.5);
  const mesh = new THREE.Mesh(geo, mats);
  // the per-face shade folds into the material colour (Hand.frame sets brightness x shade)
  const shaded = mats.map((m) => ({ color: { setScalar: (b) => m.color.setScalar(b * m.userData.shade) } }));
  return [mesh, shaded];
}
