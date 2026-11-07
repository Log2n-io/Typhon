// Flames (DUNGN V1): the kit's torch and candle heads are static grey geometry, so the light source does not read as one.
// Each emitting piece gets an alpha-blended (it must paint over the kit's grey flame prongs), camera-facing flame sprite at its descriptor light point (ASSET `light.pos`, the
// flame), flickering with the same seeded wobble as the point light it feeds (`flicker`), so flame and pool move together.

import { Color3, Color4, Constants, Mesh, MeshBuilder, type Scene, Sprite, SpriteManager, StandardMaterial, VertexBuffer } from '@babylonjs/core';
import type { Manifest } from '../api';

/** Low-frequency wobble in [−1, 1], seeded per emitter: two incommensurate sines, no allocation. */
export function flicker(t: number, seed: number): number {
  const a = (seed * 0.618034) % 1;
  const b = (seed * 0.414214) % 1;
  return 0.6 * Math.sin(6.2832 * (1.7 * t + a)) + 0.4 * Math.sin(6.2832 * (3.1 * t + b));
}

export interface FlameSource {
  pos: [number, number, number];
  level: number;
  /** Descriptor light colour (linear RGB). */
  color: [number, number, number];
  /** Metres: the flame sprite's height (torch head vs candle wick). */
  size: number;
}

/** A 64×64 teardrop: yellow-white core, deep orange body, soft transparent rim (straight alpha). */
function flameTexture(): string {
  const c = document.createElement('canvas');
  c.width = c.height = 64;
  const g = c.getContext('2d')!;
  const img = g.createImageData(64, 64);
  for (let y = 0; y < 64; y++) {
    for (let x = 0; x < 64; x++) {
      // Teardrop: wider low, pointed top (y = 0 is the top row).
      const v = 1 - y / 63; // 0 bottom → 1 top
      const half = 0.42 * Math.sqrt(Math.max(0, 1 - v)) * (0.55 + 0.45 * Math.min(1, v * 3));
      const u = Math.abs(x / 63 - 0.5);
      const r = half > 0 ? u / half : 2;
      const dv = Math.abs(v - 0.32) / 0.68;
      const d = Math.min(1, Math.hypot(r * 0.9, dv));
      const a = Math.min(1, 1.6 * Math.max(0, 1 - d) ** 1.2);
      const core = Math.max(0, 1 - d * 2.0);
      const k = (y * 64 + x) * 4;
      img.data[k] = 255;
      img.data[k + 1] = 110 + 130 * core;
      img.data[k + 2] = 20 + 150 * core * core;
      img.data[k + 3] = 255 * a;
    }
  }
  g.putImageData(img, 0, 0);
  return c.toDataURL('image/png');
}

export class FlameField {
  private readonly scene: Scene;
  private manager: SpriteManager | null = null;
  private sprites: { s: Sprite; level: number; seed: number; size: number; color: Color4 }[] = [];
  private url: string | null = null;
  private minLevel = 0;

  constructor(scene: Scene) {
    this.scene = scene;
  }

  get count(): number {
    return this.sprites.length;
  }

  /** One sprite per source; `seedOf` gives the seed of the light the flame feeds (flame and pool flicker together). */
  set(sources: readonly FlameSource[], seedOf: (p: [number, number, number]) => number): void {
    this.manager?.dispose();
    this.manager = null;
    this.sprites = [];
    if (sources.length === 0) return;
    this.url ??= flameTexture();
    const m = new SpriteManager('flames', this.url, sources.length, { width: 64, height: 64 }, this.scene);
    m.blendMode = Constants.ALPHA_COMBINE;
    m.disableDepthWrite = true;
    m.isPickable = false;
    for (const f of sources) {
      const s = new Sprite('flame', m);
      s.position.set(f.pos[0], f.pos[1] + f.size * 0.12, f.pos[2]); // the light point is the flame's base; the sprite rises
      const color = new Color4(1, 1, 1, 1); // the texture carries the colour; the wobble modulates it
      this.sprites.push({ s, level: f.level, seed: seedOf(f.pos), size: f.size, color });
    }
    this.manager = m;
    this.setMinLevel(this.minLevel);
  }

  /** Level cut-away: flames on levels above the selected one are hidden with their level. */
  setMinLevel(level: number): void {
    this.minLevel = level;
    for (const f of this.sprites) f.s.isVisible = f.level >= level;
  }

  /** Per frame: size and brightness wobble ±10 % with the light's seed. */
  update(t: number): void {
    for (const f of this.sprites) {
      if (!f.s.isVisible) continue;
      const n = flicker(t, f.seed);
      const k = 1 + 0.1 * n;
      f.s.width = f.size * 0.6 * (1 - 0.05 * n);
      f.s.height = f.size * k;
      f.s.color.set(1, Math.min(1, 0.92 + 0.08 * n), Math.min(1, 0.9 + 0.1 * n), 1);
    }
  }
}

/**
 * Light shafts (manifest lights of colour 2, over broken ceilings): a soft additive dust cone from the hole to the floor,
 * the cone the shaft spot lights (apex at the emitter, 1.5 m above the slab). Walk height only: from above it is noise.
 */
export class ShaftField {
  private readonly scene: Scene;
  private meshes: { mesh: Mesh; level: number }[] = [];
  private material: StandardMaterial | null = null;
  private minLevel = 0;
  private walk = false;
  /** Half-angle of the cone (matches LightPool.shaftAngle / 2). */
  halfAngle = 0.42;

  constructor(scene: Scene) {
    this.scene = scene;
  }

  set(m: Manifest): void {
    for (const x of this.meshes) x.mesh.dispose();
    this.meshes = [];
    const o = m.frame.origin;
    const L = m.frame.level_m;
    if (!this.material) {
      const mat = new StandardMaterial('shaft-dust', this.scene);
      mat.disableLighting = true;
      mat.emissiveColor = new Color3(0.75, 0.85, 1.0);
      mat.alphaMode = Constants.ALPHA_ADD;
      mat.alpha = 0.999; // vertex alpha drives the gradient; < 1 puts the mesh in the blended pass
      mat.backFaceCulling = false;
      mat.disableDepthWrite = true;
      this.material = mat;
    }
    const t = Math.tan(this.halfAngle);
    for (const l of m.lights ?? []) {
      if (l.colour !== 2) continue;
      const floor = o[1]! - l.level * L;
      const above = o[1]! + l.position[1]! - (floor + L); // emitter height over the slab
      const mesh = MeshBuilder.CreateCylinder('shaft', {
        height: L,
        diameterTop: 2 * above * t,
        diameterBottom: 2 * (above + L) * t,
        tessellation: 20,
        cap: Mesh.NO_CAP,
        updatable: false,
      }, this.scene);
      // Top (the hole) faint, fading to nothing on the floor.
      const pos = mesh.getVerticesData(VertexBuffer.PositionKind)!;
      const colors = new Float32Array((pos.length / 3) * 4);
      for (let v = 0; v < pos.length / 3; v++) {
        const h = pos[v * 3 + 1]! / L + 0.5; // 0 floor → 1 hole
        const a = 0.22 * h * h;
        colors.set([a, a, a, a], v * 4);
      }
      mesh.setVerticesData(VertexBuffer.ColorKind, colors);
      mesh.hasVertexAlpha = true;
      mesh.useVertexColors = true;
      mesh.material = this.material;
      mesh.isPickable = false;
      mesh.position.set(o[0]! + l.position[0]!, floor + L / 2, o[2]! + l.position[2]!);
      mesh.freezeWorldMatrix();
      this.meshes.push({ mesh, level: l.level });
      // The daylight above the hole: a pale unlit patch just under the emitter, seen through the broken tile. Without it the
      // hole is the same black void as above every intact tile, and the shaft has no visible source.
      const sky = MeshBuilder.CreateDisc('shaft-sky', { radius: 1.9, tessellation: 24, sideOrientation: Mesh.DOUBLESIDE }, this.scene);
      sky.rotation.x = Math.PI / 2;
      sky.position.set(o[0]! + l.position[0]!, o[1]! + l.position[1]! - 0.3, o[2]! + l.position[2]!);
      sky.material = this.skyMaterial();
      sky.isPickable = false;
      sky.freezeWorldMatrix();
      this.meshes.push({ mesh: sky, level: l.level });
    }
    this.apply();
  }

  setMinLevel(level: number): void {
    this.minLevel = level;
    this.apply();
  }

  private sky: StandardMaterial | null = null;

  private skyMaterial(): StandardMaterial {
    if (!this.sky) {
      const mat = new StandardMaterial('shaft-sky', this.scene);
      mat.disableLighting = true;
      mat.emissiveColor = new Color3(0.78, 0.86, 0.95);
      this.sky = mat;
    }
    return this.sky;
  }

  setWalk(walk: boolean): void {
    this.walk = walk;
    this.apply();
  }

  get count(): number {
    return this.meshes.length;
  }

  private apply(): void {
    for (const x of this.meshes) x.mesh.setEnabled(this.walk && x.level >= this.minLevel);
  }
}
