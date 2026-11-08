// Sky, fog and day-night (README §7.1 item 4).
//
// One sky function, `terraSky(dir)`, gives the sky colour in a world direction: a zenith → horizon gradient plus a sun glow.
// The dome draws it; every fogged surface mixes towards the SAME function at its own view direction, so distant terrain
// melts into the sky behind it (sunset glow included) and there is no far-plane edge to see. Babylon's fog is one flat
// colour, so the fog include is replaced: materials carrying the TerraSkyFog plugin (every Standard and PBR material, via
// RegisterMaterialPlugin) take the sky-fog path, anything else keeps Babylon's. ShaderMaterials (the impostors) call the
// same GLSL through SKY_FOG_GLSL.
//
// The time of day drives everything through one ramp keyed by sun elevation: sky colours, sun and hemisphere lights, the
// terrain's shade colour (SHADE_COLOR), and below the horizon a cool moon light so night stays readable.

import {
  Color3, Constants, DirectionalLight, type Effect, HemisphericLight, type Material, MaterialPluginBase, type Mesh, MeshBuilder,
  RegisterMaterialPlugin, Scene, ShaderMaterial, ShaderStore, type StandardMaterial, type UniformBuffer, Vector3,
} from '@babylonjs/core';
import '@babylonjs/core/Shaders/ShadersInclude/fogFragment'; // registers the include replaced below, whatever the import order
import { SHADE_COLOR } from './terrain-patch';

import { terraFlags } from './flags';

/** Uniforms of the sky function, the same names in the plugin UBO, the dome and the impostors. */
export const SKY_UNIFORMS = ['terraSunW', 'terraZenith', 'terraHorizon', 'terraGlow', 'terraFogP', 'terraFogQ'] as const;

export const SKY_UNIFORM_DECL = 'uniform vec3 terraSunW;\nuniform vec3 terraZenith;\nuniform vec3 terraHorizon;\nuniform vec3 terraGlow;\n'
  + 'uniform vec4 terraFogP;\nuniform vec2 terraFogQ;\n';

/**
 * The sky and fog functions (gamma-space colours, like StandardMaterial's output). `rel` is the eye → surface vector in
 * world axes. terraFogP = (fog start, fog end, aerial density per m at the base height, 1 / height falloff in m);
 * terraFogQ = (eye height, base height). Must not contain the word "c-o-l-o-r": Babylon's include arguments
 * (`#include<fogFragment>(color,finalColor)`) are substituted as a plain regex over the include's text.
 */
// terraSky: a zero-slope horizon gradient (no Mach band where the dome clamps), half way to the zenith by ~10 deg (4c: haze
// only near the horizon), plus a broad glow hugging the horizon (sunset band) and a tight halo round the sun. No // comments
// inside the GLSL (Babylon splits shader lines on ';').
export const SKY_FOG_GLSL = `
vec3 terraSky(vec3 d) {
  float up = max(d.y, 0.0);
  float up2 = up * up;
  vec3 c = mix(terraHorizon, terraZenith, up2 * 1.03 / (up2 + 0.03));
  float s = max(dot(d, terraSunW), 0.0);
  float band = (1.0 - up) * (1.0 - up) * (1.0 - up);
  return min(c + terraGlow * (0.5 * pow(s, 4.0) * band + 0.5 * pow(s, 64.0)), vec3(1.0));
}
float terraFogAmount(vec3 rel) {
  float d = length(rel);
  float lin = clamp((d - terraFogP.x) / max(terraFogP.y - terraFogP.x, 1.0), 0.0, 1.0);
  float h = terraFogQ.x + 0.5 * rel.y - terraFogQ.y;
  float aerial = 1.0 - exp(-d * terraFogP.z * exp(-max(h, 0.0) * terraFogP.w));
  return max(lin * lin * (3.0 - 2.0 * lin), aerial);
}
vec3 terraFogMix(vec3 c, vec3 rel) {
  return mix(c, terraSky(rel / max(length(rel), 1e-3)), terraFogAmount(rel));
}
`;

if (/color/i.test(SKY_FOG_GLSL)) throw new Error('SKY_FOG_GLSL must not contain the include-argument word');

// Babylon's fog include, with the sky-fog branch in front of it. PBR works in linear space: back to gamma for the mix, so a
// PBR prop and a StandardMaterial terrain at the same distance fog to the same colour.
const BABYLON_FOG = ShaderStore.IncludesShadersStore['fogFragment'];
if (!BABYLON_FOG) throw new Error("Babylon's fogFragment include is not registered");
if (!BABYLON_FOG.includes('TERRA_SKYFOG')) {
  ShaderStore.IncludesShadersStore['fogFragment'] = `#ifdef TERRA_SKYFOG
#ifdef FOG
#ifdef PBR
color.rgb = toLinearSpace(terraFogMix(toGammaSpace(color.rgb), vPositionW - vEyePosition.xyz));
#else
color.rgb = terraFogMix(color.rgb, vPositionW - vEyePosition.xyz);
#endif
#endif
#else
${BABYLON_FOG}
#endif
`;
}

/** The values every sky-fog user binds this frame (written by Sky.update). */
export const skyState = {
  sunW: new Vector3(0, 1, 0),
  zenith: new Color3(0.32, 0.53, 0.85),
  horizon: new Color3(0.64, 0.76, 0.88),
  glow: new Color3(0, 0, 0),
  fogStart: 900,
  fogEnd: 1500,
  /** Aerial perspective at the base height, per metre (1 − e^(−d·density)). */
  density: 1 / 4000,
  /** Height over which the aerial density falls by e. */
  falloffM: 400,
  /** Lantern glow and point-light level, 0 by day → 1 at night (4c; set by Sky.setTime). */
  lampGlow: 0,
  eyeY: 0,
  baseY: 0,
};

/** Binds the sky uniforms. Runs per material per frame: no closure, no allocation (GC, CLINT perf window #15). */
export function bindSky(e: Effect | UniformBuffer): void {
  const s = skyState;
  if ('updateFloat3' in e) {
    e.updateFloat3('terraSunW', s.sunW.x, s.sunW.y, s.sunW.z);
    e.updateFloat3('terraZenith', s.zenith.r, s.zenith.g, s.zenith.b);
    e.updateFloat3('terraHorizon', s.horizon.r, s.horizon.g, s.horizon.b);
    e.updateFloat3('terraGlow', s.glow.r, s.glow.g, s.glow.b);
    e.updateFloat4('terraFogP', s.fogStart, s.fogEnd, s.density, 1 / s.falloffM);
    e.updateFloat2('terraFogQ', s.eyeY, s.baseY);
  } else {
    e.setFloat3('terraSunW', s.sunW.x, s.sunW.y, s.sunW.z);
    e.setFloat3('terraZenith', s.zenith.r, s.zenith.g, s.zenith.b);
    e.setFloat3('terraHorizon', s.horizon.r, s.horizon.g, s.horizon.b);
    e.setFloat3('terraGlow', s.glow.r, s.glow.g, s.glow.b);
    e.setFloat4('terraFogP', s.fogStart, s.fogEnd, s.density, 1 / s.falloffM);
    e.setFloat2('terraFogQ', s.eyeY, s.baseY);
  }
}

class SkyFogPlugin extends MaterialPluginBase {
  constructor(material: Material) {
    super(material, 'TerraSkyFog', 300, { TERRA_SKYFOG: false });
    this._enable(true);
  }

  override getClassName(): string {
    return 'TerraSkyFogPlugin';
  }

  override prepareDefines(defines: { [k: string]: unknown }): void {
    defines['TERRA_SKYFOG'] = true;
  }

  override getUniforms() {
    return {
      ubo: [{ name: 'terraSunW', size: 3, type: 'vec3' }, { name: 'terraZenith', size: 3, type: 'vec3' }, { name: 'terraHorizon', size: 3, type: 'vec3' },
        { name: 'terraGlow', size: 3, type: 'vec3' }, { name: 'terraFogP', size: 4, type: 'vec4' }, { name: 'terraFogQ', size: 2, type: 'vec2' }],
      fragment: SKY_UNIFORM_DECL,
    };
  }

  override bindForSubMesh(ubo: UniformBuffer): void {
    bindSky(ubo);
  }

  override getCustomCode(shaderType: string): { [point: string]: string } | null {
    return shaderType === 'fragment' ? { CUSTOM_FRAGMENT_DEFINITIONS: SKY_FOG_GLSL } : null;
  }
}

// Every Standard and PBR material created after the first Sky (terrain, water, sea, roads, placeholders, glTF props — and the
// caller's own materials: one fog for the whole frame). Registered once, from the Sky constructor, when terraFlags.skyFog.
let skyFogRegistered = false;
function registerSkyFog(): void {
  if (skyFogRegistered || !terraFlags.skyFog) return;
  skyFogRegistered = true;
  RegisterMaterialPlugin('TerraSkyFog', (m) => {
    const cls = m.getClassName();
    return cls === 'StandardMaterial' || cls === 'PBRMaterial' ? new SkyFogPlugin(m) : null;
  });
}

type C3 = readonly [number, number, number];

/** One key of the day ramp, at a sun elevation in degrees. Colours in gamma space. */
interface Key {
  elev: number;
  zenith: C3;
  horizon: C3;
  glow: C3;
  sun: C3;
  sunI: number;
  moonI: number;
  hemi: C3;
  hemiI: number;
  ground: C3;
  shade: C3;
}

// The two day keys (30°, 60°) reproduce the pre-item-4 look: hemisphere white × 0.55 over (0.35, 0.33, 0.3), white sun × 0.95,
// shade (0.3, 0.37, 0.5).
const RAMP: readonly Key[] = [
  { elev: -18, zenith: [0.02, 0.03, 0.08], horizon: [0.06, 0.08, 0.15], glow: [0, 0, 0], sun: [1, 0.4, 0.2], sunI: 0, moonI: 0.55,
    hemi: [0.4, 0.5, 0.85], hemiI: 0.17, ground: [0.06, 0.06, 0.08], shade: [0.06, 0.08, 0.18] },
  { elev: -8, zenith: [0.08, 0.11, 0.24], horizon: [0.24, 0.23, 0.36], glow: [0.1, 0.05, 0.06], sun: [1, 0.4, 0.2], sunI: 0, moonI: 0.25,
    hemi: [0.6, 0.62, 0.85], hemiI: 0.24, ground: [0.14, 0.13, 0.14], shade: [0.18, 0.18, 0.32] },
  { elev: -2, zenith: [0.2, 0.27, 0.45], horizon: [0.78, 0.52, 0.42], glow: [0.45, 0.2, 0.08], sun: [1, 0.45, 0.2], sunI: 0, moonI: 0,
    hemi: [0.95, 0.78, 0.7], hemiI: 0.4, ground: [0.3, 0.25, 0.22], shade: [0.32, 0.26, 0.34] },
  { elev: 4, zenith: [0.28, 0.42, 0.66], horizon: [0.86, 0.64, 0.48], glow: [0.45, 0.25, 0.08], sun: [1, 0.6, 0.35], sunI: 0.5, moonI: 0,
    hemi: [1, 0.9, 0.82], hemiI: 0.48, ground: [0.33, 0.3, 0.27], shade: [0.32, 0.32, 0.42] },
  { elev: 12, zenith: [0.32, 0.5, 0.78], horizon: [0.82, 0.8, 0.78], glow: [0.3, 0.22, 0.12], sun: [1, 0.84, 0.66], sunI: 0.8, moonI: 0,
    hemi: [1, 0.97, 0.95], hemiI: 0.5, ground: [0.35, 0.33, 0.3], shade: [0.3, 0.36, 0.48] },
  { elev: 30, zenith: [0.22, 0.45, 0.82], horizon: [0.72, 0.82, 0.92], glow: [0.28, 0.24, 0.17], sun: [1, 0.96, 0.9], sunI: 0.93, moonI: 0,
    hemi: [1, 1, 1], hemiI: 0.55, ground: [0.35, 0.33, 0.3], shade: [0.3, 0.37, 0.5] },
  { elev: 60, zenith: [0.19, 0.41, 0.8], horizon: [0.7, 0.8, 0.92], glow: [0.22, 0.2, 0.15], sun: [1, 1, 1], sunI: 0.95, moonI: 0,
    hemi: [1, 1, 1], hemiI: 0.55, ground: [0.35, 0.33, 0.3], shade: [0.3, 0.37, 0.5] },
];

const MOON: C3 = [0.6, 0.68, 0.95];
/** Highest sun elevation of the day (noon), degrees. */
const NOON_ELEV_DEG = 62;

/** Unit vector towards the sun at `hours` (0–24): rises in the east (+X), noon in the south (+Z, D16: −Z is north). */
export function sunDirection(hours: number, out = new Vector3()): Vector3 {
  const h = ((hours - 12) / 24) * Math.PI * 2, e = (NOON_ELEV_DEG * Math.PI) / 180;
  return out.set(-Math.sin(h), Math.cos(h) * Math.sin(e), Math.cos(h) * Math.cos(e)).normalize();
}

/** The ramp at a sun elevation (degrees), linear between keys, clamped at both ends. Pure: exported for tests. */
export function rampAt(elevDeg: number): Key {
  const i = RAMP.findIndex((k) => k.elev >= elevDeg);
  if (i <= 0) return RAMP[i === 0 ? 0 : RAMP.length - 1]!;
  const a = RAMP[i - 1]!, b = RAMP[i]!, t = (elevDeg - a.elev) / (b.elev - a.elev);
  const l = (x: number, y: number) => x + (y - x) * t;
  const l3 = (x: C3, y: C3): C3 => [l(x[0], y[0]), l(x[1], y[1]), l(x[2], y[2])];
  return {
    elev: elevDeg, zenith: l3(a.zenith, b.zenith), horizon: l3(a.horizon, b.horizon), glow: l3(a.glow, b.glow), sun: l3(a.sun, b.sun),
    sunI: l(a.sunI, b.sunI), moonI: l(a.moonI, b.moonI), hemi: l3(a.hemi, b.hemi), hemiI: l(a.hemiI, b.hemiI), ground: l3(a.ground, b.ground),
    shade: l3(a.shade, b.shade),
  };
}

const DOME_VS = `precision highp float;
attribute vec3 position;
uniform mat4 world;
uniform mat4 viewProjection;
varying vec3 vDir;
void main(void) {
  vDir = position;
  gl_Position = viewProjection * world * vec4(position, 1.0);
  gl_Position.z = gl_Position.w; // on the far plane: drawn only where nothing else is, in any draw order
}`;

const DOME_FS = `precision highp float;
${SKY_UNIFORM_DECL}
uniform vec3 terraSunDisc;
uniform vec4 terraMoon;
uniform float terraStars;
varying vec3 vDir;
${SKY_FOG_GLSL}
float terraStarHash(vec3 p) { return fract(sin(dot(p, vec3(127.1, 311.7, 74.7))) * 43758.5453); }
void main(void) {
  vec3 d = normalize(vDir);
  // Below the horizon the dome shows the horizon's own colour, as fully fogged terrain does: no seam where the terrain ends.
  vec3 c = terraSky(d); // the same call as the fog (terraSky clamps the gradient below the horizon itself)
  float s = dot(d, terraSunW);
  c += terraSunDisc * smoothstep(0.99994, 0.99997, s) * step(0.0, d.y);
  // 4c night: a hash star field (dome only: never in the fog) and the moon disc, both fading in after dusk.
  if (terraStars > 0.0 && d.y > 0.0) {
    vec3 sp = d * 260.0;
    vec3 cell = floor(sp);
    float h = terraStarHash(cell);
    if (h > 0.9955) {
      float r = length(fract(sp) - 0.5);
      float b = (h - 0.9955) / 0.0045;
      c += vec3(0.85, 0.9, 1.0) * terraStars * (0.35 + 0.65 * b) * smoothstep(0.32, 0.0, r) * smoothstep(0.0, 0.2, d.y);
    }
  }
  float ms = dot(d, terraMoon.xyz);
  c += vec3(0.75, 0.82, 1.0) * terraMoon.w * (smoothstep(0.99955, 0.99975, ms) + 0.12 * pow(max(ms, 0.0), 300.0)) * step(0.0, d.y);
  gl_FragColor = vec4(c, 1.0);
}`;

/** The sky dome and the day ramp. Create it before any material (the fog plugin attaches on creation). */
export class Sky {
  readonly dome: Mesh;
  private readonly scene: Scene;
  private readonly sun: DirectionalLight;
  private readonly hemi: HemisphericLight;
  private readonly disc = new Color3();
  /** Night sky (4c): direction to the moon, its disc brightness, the star-field strength. */
  private readonly moonW = new Vector3(0, 1, 0);
  private moonDisc = 0;
  private stars = 0;
  private hours = 11;
  private readonly dimmed: { mat: StandardMaterial; base: Color3 }[] = [];

  constructor(scene: Scene, sun: DirectionalLight, hemi: HemisphericLight) {
    this.scene = scene;
    this.sun = sun;
    this.hemi = hemi;
    registerSkyFog();
    ShaderStore.ShadersStore['terraSkyVertexShader'] = DOME_VS;
    ShaderStore.ShadersStore['terraSkyFragmentShader'] = DOME_FS;
    const mat = new ShaderMaterial('terraSky', scene, 'terraSky', {
      attributes: ['position'],
      uniforms: ['world', 'viewProjection', ...SKY_UNIFORMS, 'terraSunDisc', 'terraMoon', 'terraStars'],
    });
    mat.backFaceCulling = false;
    mat.disableDepthWrite = true;
    mat.depthFunction = Constants.LEQUAL;
    mat.onBindObservable.add(() => {
      const e = mat.getEffect();
      bindSky(e);
      e.setColor3('terraSunDisc', this.disc);
      e.setFloat4('terraMoon', this.moonW.x, this.moonW.y, this.moonW.z, this.moonDisc);
      e.setFloat('terraStars', this.stars);
    });
    this.dome = MeshBuilder.CreateSphere('sky', { diameter: 100, segments: 48 }, scene);
    this.dome.material = mat;
    this.dome.infiniteDistance = true;
    this.dome.isPickable = false;
    this.dome.alwaysSelectAsActiveMesh = true;
    this.dome.setEnabled(terraFlags.skyFog);
    scene.fogMode = Scene.FOGMODE_LINEAR; // keeps the FOG define on; the sky-fog branch replaces the maths
    this.setTime(this.hours);
  }

  /** Removes the dome (the process-wide fog plugin stays registered: it only acts on materials while a sky state exists). */
  dispose(): void {
    this.dome.dispose(false, true);
    this.dimmed.length = 0;
  }

  /** Scale an unlit material's emissive colour (its current value = full daylight) with the light level. */
  dimEmissive(mat: StandardMaterial): void {
    this.dimmed.push({ mat, base: mat.emissiveColor.clone() });
    this.setTime(this.hours);
  }

  get time(): number {
    return this.hours;
  }

  /** Time of day in hours, 0–24. */
  setTime(hours: number): void {
    this.hours = ((hours % 24) + 24) % 24;
    const s = sunDirection(this.hours, skyState.sunW);
    const k = rampAt((Math.asin(s.y) * 180) / Math.PI);
    skyState.zenith.set(...k.zenith);
    skyState.horizon.set(...k.horizon);
    skyState.glow.set(...k.glow);
    this.disc.set(k.sun[0] * k.sunI * 1.5, k.sun[1] * k.sunI * 1.5, k.sun[2] * k.sunI * 1.5);
    // Lanterns light up through dusk: off above 4°, full from 3° below the horizon.
    const sunElev = (Math.asin(s.y) * 180) / Math.PI;
    skyState.lampGlow = Math.min(1, Math.max(0, (4 - sunElev) / 7));
    // The directional light is the sun by day and a moon (opposite azimuth, never low) at night; both fade out around dusk.
    const elev = (Math.asin(s.y) * 180) / Math.PI;
    this.moonW.set(-s.x, Math.abs(s.y) * 0.6 + 0.35, -s.z).normalize();
    this.stars = Math.min(1, Math.max(0, (-elev - 4) / 10));
    this.moonDisc = Math.min(1, Math.max(0, (-elev - 2) / 8));
    if (k.sunI >= k.moonI) {
      this.sun.direction.set(-s.x, -s.y, -s.z);
      this.sun.diffuse.set(...k.sun);
      this.sun.intensity = k.sunI;
    } else {
      const m = this.moonW;
      this.sun.direction.set(-m.x, -m.y, -m.z);
      this.sun.diffuse.set(...MOON);
      this.sun.intensity = k.moonI;
    }
    this.hemi.diffuse.set(...k.hemi);
    this.hemi.intensity = k.hemiI;
    this.hemi.groundColor.set(...k.ground);
    // Unlit (emissive) materials follow the light level, or the water glows at night. 1 at the day keys.
    const day = Math.min(1, (k.hemiI + 0.5 * Math.max(k.sunI, k.moonI)) / (0.55 + 0.5 * 0.95));
    for (const d of this.dimmed) d.mat.emissiveColor.set(d.base.r * day * k.hemi[0], d.base.g * day * k.hemi[1], d.base.b * day * k.hemi[2]);
    SHADE_COLOR[0] = k.shade[0];
    SHADE_COLOR[1] = k.shade[1];
    SHADE_COLOR[2] = k.shade[2];
    this.scene.fogColor.set(...k.horizon);
    this.scene.clearColor.set(k.horizon[0], k.horizon[1], k.horizon[2], 1);
  }

  /** Per frame: the eye height (height fog) and the fog band of the view distance. */
  update(eyeY: number, baseY: number, viewDistanceM: number): void {
    skyState.eyeY = eyeY;
    skyState.baseY = baseY;
    skyState.fogStart = viewDistanceM * 0.8; // 4c: a narrower band (0.6 smeared big slopes near hill crests); aerial does the rest
    skyState.fogEnd = viewDistanceM;
  }
}
