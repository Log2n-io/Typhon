// Contact shade (DUNGN V1): floors darken where they meet walls and props, and walls and props darken at their base, so
// geometry sits on the floor instead of floating on flat light. No SSAO pass: the walk raster (walk.bin, 0.5 m) already
// knows every blocked sample, so a distance transform of it, one texture slice per level, is the contact field. A material
// plugin on the kit's PBR materials samples it at the fragment's world XZ and lifts it with height above the level floor
// (full shade at the floor, none from ~1.1 m up), applied to diffuse and ambient before fog and tone mapping.

import {
  type AbstractEngine,
  Constants,
  type Material,
  MaterialPluginBase,
  type MaterialDefines,
  RawTexture,
  type Scene,
  type SubMesh,
  Texture,
  type UniformBuffer,
} from '@babylonjs/core';
import type { WalkBin } from '../bundle/codec';
import { WalkFlag } from '../bundle/codec';

const SAMPLE_M = 0.5;

/** The per-dungeon field shared by every plugin instance. */
export class ContactField {
  texture: RawTexture | null = null;
  /** origin x, origin z, level-0 floor y, level height. */
  readonly a = [0, 0, 0, 4];
  /** 1 / width m, 1 / depth m, level slices, strength. */
  readonly b = [1, 1, 1, 0];
  /** Darkening at the contact line (0 = off); the shade falls off with distance as exp(−d / falloffM). */
  strength = 0.9;
  falloffM = 0.6;
  /** Debug: samples more lit than shaded, of all. */
  stats = { lit: 0, n: 0 };

  build(walk: WalkBin, origin: readonly number[], levelM: number, scene: Scene): void {
    this.texture?.dispose();
    this.texture = null;
    if (walk.levels.length === 0) return;
    let i0 = Infinity, j0 = Infinity, i1 = -Infinity, j1 = -Infinity, slices = 0;
    for (const lv of walk.levels) {
      i0 = Math.min(i0, lv.i0 - 1);
      j0 = Math.min(j0, lv.j0 - 1);
      i1 = Math.max(i1, lv.i0 + lv.width + 1);
      j1 = Math.max(j1, lv.j0 + lv.depth + 1);
      slices = Math.max(slices, lv.level + 1);
    }
    i1 = i0 + Math.ceil((i1 - i0) / 4) * 4; // rows of a 1-byte texture: a multiple of 4 (WebGL's default unpack alignment)
    const W = i1 - i0;
    const D = j1 - j0;
    const data = new Uint8Array(W * D * slices).fill(255);
    const dist = new Float32Array(W * D);
    const INF = 1e9;
    const k1 = this.falloffM / SAMPLE_M;
    for (const lv of walk.levels) {
      // Chamfer distance (in samples) to the nearest blocked sample: anything not walkable, or off the level's grid.
      dist.fill(0);
      for (let z = 0; z < lv.depth; z++) {
        for (let x = 0; x < lv.width; x++) {
          if (lv.flags[z * lv.width + x]! & WalkFlag.Walkable) dist[(z + lv.j0 - j0) * W + (x + lv.i0 - i0)] = INF;
        }
      }
      const d1 = 1, d2 = Math.SQRT2;
      for (let z = 1; z < D; z++) {
        for (let x = 1; x < W - 1; x++) {
          const k = z * W + x;
          if (dist[k] === 0) continue;
          dist[k] = Math.min(dist[k]!, dist[k - 1]! + d1, dist[k - W]! + d1, dist[k - W - 1]! + d2, dist[k - W + 1]! + d2);
        }
      }
      for (let z = D - 2; z >= 0; z--) {
        for (let x = W - 2; x >= 1; x--) {
          const k = z * W + x;
          if (dist[k] === 0) continue;
          dist[k] = Math.min(dist[k]!, dist[k + 1]! + d1, dist[k + W]! + d1, dist[k + W + 1]! + d2, dist[k + W - 1]! + d2);
        }
      }
      // Stored: 1 − shade, shade = exp(−d / falloff), measured from the sample centre to the blocked sample's edge.
      const base = lv.level * W * D;
      for (let k = 0; k < W * D; k++) {
        const d = dist[k]!;
        const s = d === 0 ? 1 : Math.exp(-Math.max(0, d - 0.5) / k1);
        data[base + k] = Math.round(255 * (1 - s));
      }
    }
    let lit = 0;
    for (let k = 0; k < data.length; k++) lit += data[k]! > 128 ? 1 : 0;
    this.stats = { lit, n: data.length };
    // R8 (a LUMINANCE upload read back as 0 under WebGL2 here).
    const tex = new RawTexture(data, W, D * slices, Constants.TEXTUREFORMAT_R, scene, false, false, Texture.BILINEAR_SAMPLINGMODE,
      Constants.TEXTURETYPE_UNSIGNED_BYTE);
    tex.wrapU = Texture.CLAMP_ADDRESSMODE;
    tex.wrapV = Texture.CLAMP_ADDRESSMODE;
    this.texture = tex;
    this.a[0] = origin[0]! + i0 * SAMPLE_M;
    this.a[1] = origin[2]! + j0 * SAMPLE_M;
    this.a[2] = origin[1]!;
    this.a[3] = levelM;
    this.b[0] = 1 / (W * SAMPLE_M);
    this.b[1] = 1 / (D * SAMPLE_M);
    this.b[2] = slices;
  }
}

export const contactField = new ContactField();

export class ContactShadePlugin extends MaterialPluginBase {
  static readonly NAME = 'ContactShade';

  constructor(material: Material) {
    super(material, ContactShadePlugin.NAME, 200, { CONTACTSHADE: false });
    this._enable(true);
  }

  /** Installs the plugin on every PBR material of the scene that lacks it (kit templates arrive per bundle). */
  static installAll(scene: Scene): void {
    for (const m of scene.materials) {
      if (m.getClassName() !== 'PBRMaterial') continue;
      if (m.pluginManager?.getPlugin(ContactShadePlugin.NAME)) continue;
      new ContactShadePlugin(m);
    }
  }

  override getClassName(): string {
    return 'ContactShadePlugin';
  }

  override prepareDefines(defines: MaterialDefines): void {
    defines['CONTACTSHADE'] = contactField.texture !== null && contactField.strength > 0;
  }

  override isReadyForSubMesh(): boolean {
    return !contactField.texture || contactField.texture.isReady();
  }

  override getSamplers(samplers: string[]): void {
    samplers.push('contactShadeTex');
  }

  override getUniforms(): { ubo: { name: string; size: number; type: string }[]; fragment: string } {
    return {
      ubo: [
        { name: 'contactShadeA', size: 4, type: 'vec4' },
        { name: 'contactShadeB', size: 4, type: 'vec4' },
        { name: 'contactShadeO', size: 4, type: 'vec4' },
      ],
      fragment: `#ifdef CONTACTSHADE
uniform vec4 contactShadeA;
uniform vec4 contactShadeB;
uniform vec4 contactShadeO;
#endif`,
    };
  }

  override bindForSubMesh(ubo: UniformBuffer, scene: Scene, _engine: AbstractEngine, _subMesh: SubMesh): void {
    const f = contactField;
    if (!f.texture) return;
    // Large-world rendering (D6) puts vPositionW in a floating-origin frame: add the offset back to get world coordinates.
    const o = scene.floatingOriginMode ? scene.floatingOriginOffset : null;
    ubo.updateFloat4('contactShadeO', o ? o.x : 0, o ? o.y : 0, o ? o.z : 0, 0);
    ubo.updateFloat4('contactShadeA', f.a[0]!, f.a[1]!, f.a[2]!, f.a[3]!);
    ubo.updateFloat4('contactShadeB', f.b[0]!, f.b[1]!, f.b[2]!, f.strength);
    ubo.setTexture('contactShadeTex', f.texture);
  }

  override getCustomCode(shaderType: string): { [pointName: string]: string } | null {
    if (shaderType !== 'fragment') return null;
    return {
      CUSTOM_FRAGMENT_DEFINITIONS: `#ifdef CONTACTSHADE
uniform sampler2D contactShadeTex;
#endif`,
      CUSTOM_FRAGMENT_BEFORE_FINALCOLORCOMPOSITION: `#ifdef CONTACTSHADE
{
  vec3 csW = vPositionW + contactShadeO.xyz;
  float csL = clamp(floor((contactShadeA.z - csW.y) / contactShadeA.w + 0.975), 0.0, contactShadeB.z - 1.0);
  float csH = csW.y - (contactShadeA.z - csL * contactShadeA.w);
  vec2 csUv = vec2((csW.x - contactShadeA.x) * contactShadeB.x,
                   ((csW.z - contactShadeA.y) * contactShadeB.y + csL) / contactShadeB.z);
  float csAo = texture2D(contactShadeTex, csUv).r;
  float csF = 1.0 - contactShadeB.w * (1.0 - csAo) * (1.0 - smoothstep(0.0, 1.4, csH));
  finalDiffuse *= csF;
  finalAmbient *= csF;
}
#endif`,
    };
  }
}
