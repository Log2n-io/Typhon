// Z-fight probe (dev tool, loaded on demand through terra.dev()). A real edge moves monotonically when the camera creeps
// forward; a depth-precision tie flips back and forth. The probe steps the camera `steps` × `stepM` along its view
// direction, classifies every pixel (sky / water / ground) at each step, and counts pixels whose class toggles ≥ 2 times.

import type { Camera, Engine, Scene, Vector3 } from '@babylonjs/core';

export interface Pose {
  name: string;
  x: number;
  y: number;
  z: number;
  pitch: number;
  yaw: number;
}

interface Terra {
  engine: Engine;
  scene: Scene;
  fly: { camera: Camera & { position: Vector3; rotation: Vector3; getDirection(v: Vector3): Vector3 } };
  streamer: { stats: { inFlight: number; queued: number } };
}

const SKY = [158, 189, 219];
let lastMask: { w: number; h: number; mask: Uint8Array } | null = null;

const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));

export async function settle(t: Terra): Promise<void> {
  for (let k = 0; k < 400; k++) {
    await sleep(250);
    if (k > 8 && t.streamer.stats.inFlight === 0 && t.streamer.stats.queued === 0) break;
  }
  await sleep(1000);
}

function grab(t: Terra): { w: number; h: number; px: Uint8Array } {
  t.scene.render();
  const gl = (t.engine as unknown as { _gl: WebGL2RenderingContext })._gl;
  const w = gl.drawingBufferWidth, h = gl.drawingBufferHeight, px = new Uint8Array(w * h * 4);
  gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, px);
  return { w, h, px };
}

/** 0 sky, 1 water (blue-dominant), 2 ground. */
function cls(px: Uint8Array, p: number): number {
  const r = px[p]!, g = px[p + 1]!, b = px[p + 2]!;
  if (Math.abs(r - SKY[0]!) + Math.abs(g - SKY[1]!) + Math.abs(b - SKY[2]!) < 12) return 0;
  return b > r + 25 && b > g + 5 ? 1 : 2;
}

/** Pixels whose class toggles ≥ 2 times over the creep. */
export async function zfight(t: Terra, pose: Pose, steps = 16, stepM = 0.02): Promise<number> {
  const cam = t.fly.camera;
  cam.position.set(pose.x, pose.y, pose.z);
  cam.rotation.set(pose.pitch, pose.yaw, 0);
  await settle(t);
  const V = cam.position.constructor as new (x: number, y: number, z: number) => Vector3;
  const fwd = cam.getDirection(new V(0, 0, 1));
  let prev: Uint8Array | null = null;
  let toggles: Uint8Array | null = null;
  let w = 0, h = 0;
  for (let k = 0; k <= steps; k++) {
    cam.position.set(pose.x + fwd.x * stepM * k, pose.y + fwd.y * stepM * k, pose.z + fwd.z * stepM * k);
    const f = grab(t);
    w = f.w;
    h = f.h;
    const c = new Uint8Array(w * h);
    for (let i = 0, p = 0; i < c.length; i++, p += 4) c[i] = cls(f.px, p);
    if (prev && toggles) {
      for (let i = 0; i < c.length; i++) if (c[i] !== prev[i]) toggles[i]!++;
    } else {
      toggles = new Uint8Array(w * h);
    }
    prev = c;
  }
  cam.position.set(pose.x, pose.y, pose.z);
  let n = 0;
  const mask = new Uint8Array(w * h);
  for (let i = 0; i < toggles!.length; i++) {
    if (toggles![i]! >= 2) {
      n++;
      mask[i] = 1;
    }
  }
  lastMask = { w, h, mask };
  return n;
}

/** Overlays the last probe's toggling pixels in red (readPixels is bottom-up). */
export function showMask(): void {
  if (!lastMask) return;
  let c = document.getElementById('zmask') as HTMLCanvasElement | null;
  if (!c) {
    c = document.createElement('canvas');
    c.id = 'zmask';
    c.style.cssText = 'position:fixed;left:0;top:0;width:100vw;height:100vh;pointer-events:none;z-index:50';
    document.body.appendChild(c);
  }
  const { w, h, mask } = lastMask;
  c.width = w;
  c.height = h;
  const ctx = c.getContext('2d')!;
  const img = ctx.createImageData(w, h);
  for (let y = 0; y < h; y++) {
    for (let x = 0; x < w; x++) {
      if (mask[(h - 1 - y) * w + x]) {
        const p = (y * w + x) * 4;
        img.data[p] = 255;
        img.data[p + 3] = 255;
      }
    }
  }
  ctx.putImageData(img, 0, 0);
}

export function hideMask(): void {
  document.getElementById('zmask')?.remove();
}

/** The probe poses of the 2026-11-06 fix: Loïc's lake view, a river bank, a river mouth on the coast, a lake shore close up. */
export const POSES: Pose[] = [
  { name: 'lake view (Loïc)', x: 1520, y: 375, z: -1594, pitch: -0.15, yaw: 0 },
  { name: 'river bank', x: -443, y: 57, z: -6595, pitch: -0.37, yaw: 0.79 },
  { name: 'river mouth / coast', x: -292, y: 44, z: -7108, pitch: -0.64, yaw: 0.79 },
];
