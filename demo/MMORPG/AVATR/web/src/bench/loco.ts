/**
 * Locomotion viewer (lab `?loco=1`, README §8 "blend-space debugger"): one character driven by a speed / direction pad,
 * a low camera on the feet and a 10 cm floor grid that travels with the world, so a planted foot that slides is visible.
 * The meter shows each planted contact's drift (same rule as `measureFootSlide`: foot within 2 cm of its lowest point,
 * drift = largest horizontal distance from where it landed). "Speed limits" clamps the input per direction to what the
 * clips support (`Mixer.clampToClips`); off = today's behaviour. The rig switch reloads with a Medium or Large character.
 */
import { Color3, MeshBuilder, Vector3, type ArcRotateCamera, type LinesMesh, type Scene, type TransformNode } from '@babylonjs/core';
import type { Mixer } from '../core/mixer';
import type { Pose } from '../core/pose';
import { vpos } from '../core/qmath';
import { worldMatrices, type Topology } from '../core/skeleton';

export const LOCO_CHARS = { medium: 'kk.adv.knight', large: 'kk.skeletons.skeleton_golem' } as const;

const GRID_HALF = 4; // metres either side of the character
const GRID_STEP = 0.1;

export class LocoController {
  private readonly grid: LinesMesh;
  private readonly world: Float32Array;
  private readonly feet: number[];
  private readonly minY: number[][];
  private readonly start: (Vector3 | null)[] = [null, null];
  private readonly drift = [0, 0];
  private readonly lastDrift = [0, 0];
  private recentMax = 0;
  private recentT = 0;
  private x = 0;
  private z = 0;
  private inF = 0;
  private inL = 0;
  private readonly applied = [0, 0];
  private limits = false;
  private camSet = false;
  private readonly readout: HTMLElement;
  private readonly k: number;

  constructor(
    scene: Scene,
    private readonly camera: ArcRotateCamera,
    private readonly topology: Topology,
    height: number,
    rig: string,
    speeds: { walk: number; run: number; back: number; side: number },
  ) {
    this.k = height / 2.3;
    this.world = new Float32Array(topology.joints.names.length * 16);
    this.feet = ['foot.l', 'foot.r'].map((n) => topology.joints.index.get(n) ?? -1).filter((j) => j >= 0);
    this.minY = this.feet.map(() => []);
    const lines: Vector3[][] = [];
    const n = Math.round(GRID_HALF / GRID_STEP);
    for (let i = -n; i <= n; i++) {
      const v = i * GRID_STEP;
      lines.push([new Vector3(v, 0, -GRID_HALF), new Vector3(v, 0, GRID_HALF)], [new Vector3(-GRID_HALF, 0, v), new Vector3(GRID_HALF, 0, v)]);
    }
    this.grid = MeshBuilder.CreateLineSystem('locoGrid', { lines }, scene);
    this.grid.color = new Color3(0.15, 0.15, 0.15);
    this.grid.position.y = 0.002;
    this.grid.isPickable = false;
    // panel: pad, presets, limits, rig, meter
    const box = document.createElement('div');
    box.style.cssText = 'position:fixed;left:12px;bottom:12px;z-index:20;background:rgba(20,20,24,.85);color:#eee;font:12px system-ui;padding:10px;border-radius:6px;width:240px';
    const pad = document.createElement('canvas');
    pad.width = pad.height = 200;
    pad.style.cssText = 'display:block;width:200px;height:200px;background:#222;border-radius:50%;cursor:crosshair;touch-action:none';
    const maxV = 5 * this.k;
    const draw = (): void => {
      const g = pad.getContext('2d');
      if (!g) {
        return;
      }
      g.clearRect(0, 0, 200, 200);
      g.strokeStyle = '#555';
      for (const r of [1.5, 3, 4.5]) {
        g.beginPath();
        g.arc(100, 100, (r * this.k / maxV) * 100, 0, Math.PI * 2);
        g.stroke();
      }
      g.beginPath();
      g.moveTo(100, 0);
      g.lineTo(100, 200);
      g.moveTo(0, 100);
      g.lineTo(200, 100);
      g.stroke();
      const dot = (f: number, l: number, c: string): void => {
        g.fillStyle = c;
        g.beginPath();
        g.arc(100 - (l / maxV) * 100, 100 - (f / maxV) * 100, 6, 0, Math.PI * 2);
        g.fill();
      };
      dot(this.inF, this.inL, '#888');
      dot(this.applied[0] ?? 0, this.applied[1] ?? 0, '#4cf');
    };
    const setFromPad = (e: PointerEvent): void => {
      const r = pad.getBoundingClientRect();
      const px = ((e.clientX - r.left) / r.width) * 2 - 1;
      const py = ((e.clientY - r.top) / r.height) * 2 - 1;
      this.inF = -py * maxV;
      this.inL = -px * maxV; // + = left (+X); the camera looks from the front, so screen left is the character's right
    };
    pad.addEventListener('pointerdown', (e) => {
      pad.setPointerCapture(e.pointerId);
      setFromPad(e);
      this.changed();
    });
    pad.addEventListener('pointermove', (e) => {
      if (e.buttons) {
        setFromPad(e);
        this.changed();
      }
    });
    box.appendChild(pad);
    const presets = document.createElement('div');
    presets.style.cssText = 'display:flex;flex-wrap:wrap;gap:4px;margin:8px 0';
    // presets: the cases the M2 AC failed, at this rig's clip speeds (backwards: 1.6 m/s at 2.3 m, above the walk-back clip)
    const r1 = (v: number): string => v.toFixed(1);
    const presets_: [string, number, number][] = [
      [`fwd walk ${r1(speeds.walk)}`, speeds.walk, 0],
      [`fwd run ${r1(speeds.run)}`, speeds.run, 0],
      [`strafe walk ${r1(speeds.walk)}`, 0, speeds.walk],
      ...(speeds.side ? [[`strafe run ${r1(speeds.side)}`, 0, speeds.side] as [string, number, number]] : []),
      [`back ${r1(1.6 * this.k)}`, -1.6 * this.k, 0],
      ['stop', 0, 0],
    ];
    for (const [label, f, l] of presets_) {
      const b = document.createElement('button');
      b.textContent = label;
      b.onclick = (): void => {
        this.inF = f;
        this.inL = l;
        this.changed();
      };
      presets.appendChild(b);
    }
    box.appendChild(presets);
    const lim = document.createElement('label');
    const cb = document.createElement('input');
    cb.type = 'checkbox';
    cb.id = 'locoLimits';
    cb.onchange = (): void => {
      this.limits = cb.checked;
      this.changed();
    };
    lim.append(cb, ' speed limits (per-direction clamp)');
    box.appendChild(lim);
    const rigRow = document.createElement('div');
    rigRow.style.margin = '6px 0';
    const sel = document.createElement('select');
    sel.id = 'locoRig';
    for (const r of Object.keys(LOCO_CHARS)) {
      const o = document.createElement('option');
      o.value = r;
      o.textContent = r === 'medium' ? 'Medium (knight)' : 'Large (golem)';
      o.selected = r === rig;
      sel.appendChild(o);
    }
    sel.onchange = (): void => {
      const u = new URL(location.href);
      u.searchParams.set('char', LOCO_CHARS[sel.value as keyof typeof LOCO_CHARS]);
      location.href = u.toString();
    };
    rigRow.append('rig ', sel);
    box.appendChild(rigRow);
    this.readout = document.createElement('pre');
    this.readout.style.cssText = 'margin:6px 0 0;font:12px ui-monospace,monospace;white-space:pre';
    box.appendChild(this.readout);
    document.body.appendChild(box);
    const tick = (): void => {
      draw();
      requestAnimationFrame(tick);
    };
    tick();
  }

  /** Input changed: the max restarts after the blend settles (1 s, the speed spring takes ~0.25 s). */
  private changed(): void {
    this.recentMax = 0;
    this.recentT = -1;
  }

  /** Before the mixer's update: input (clamped or not) into the mixer, the root advanced, the grid and camera follow. */
  frame(dt: number, m: Mixer, root: TransformNode): void {
    if (this.limits) {
      m.clampToClips(this.inF, this.inL, this.applied);
    } else {
      this.applied[0] = this.inF;
      this.applied[1] = this.inL;
    }
    const f = this.applied[0] ?? 0;
    const l = this.applied[1] ?? 0;
    m.setLocomotion(f, l);
    this.z += f * dt; // character faces +Z, lateral + = +X
    this.x += l * dt;
    root.position.set(this.x, 0, this.z);
    root.rotationQuaternion = null;
    root.rotation.set(0, 0, 0);
    // the grid snaps to whole metres under the character: its pattern is world-fixed
    this.grid.position.x = Math.round(this.x);
    this.grid.position.z = Math.round(this.z);
    const c = this.camera;
    c.target.set(this.x, 0.15 * this.k, this.z);
    if (!this.camSet) {
      c.alpha = Math.PI / 2 - 0.6; // front-left three-quarter view
      c.beta = 1.25;
      c.radius = 2.4 * this.k;
      c.minZ = 0.05;
      this.camSet = true;
    }
  }

  /** After the mixer's update: planted-contact drift per foot, world frame. */
  measure(p: Pose, dt: number): void {
    worldMatrices(this.topology, p, this.world);
    this.recentT += dt;
    if (this.recentT > 6) {
      this.recentT = 0;
      this.recentMax = 0;
    }
    const settled = this.recentT >= 0;
    this.feet.forEach((j, i) => {
      const q = vpos(this.world, j);
      const wx = q[0] + this.x;
      const wy = q[1];
      const wz = q[2] + this.z;
      const hist = this.minY[i] as number[];
      hist.push(wy);
      if (hist.length > 120) {
        hist.shift();
      }
      const lo = Math.min(...hist);
      if (wy <= lo + 0.02) {
        const s = this.start[i];
        if (!s) {
          this.start[i] = new Vector3(wx, wy, wz);
          this.drift[i] = 0;
        } else {
          this.drift[i] = Math.max(this.drift[i] ?? 0, Math.hypot(wx - s.x, wz - s.z));
        }
      } else if (this.start[i]) {
        this.lastDrift[i] = this.drift[i] ?? 0;
        if (settled) {
          this.recentMax = Math.max(this.recentMax, this.lastDrift[i] ?? 0);
        }
        this.start[i] = null;
      }
    });
    const mm = (v: number): string => String(Math.round(v * 1000)).padStart(5);
    const speed = Math.hypot(this.applied[0] ?? 0, this.applied[1] ?? 0);
    const want = Math.hypot(this.inF, this.inL);
    this.readout.textContent =
      `input   ${want.toFixed(2)} m/s\napplied ${speed.toFixed(2)} m/s${this.limits && speed < want - 1e-3 ? '  (clamped)' : ''}\n` +
      `last contact  L ${mm(this.lastDrift[0] ?? 0)} mm  R ${mm(this.lastDrift[1] ?? 0)} mm\nmax (6 s)     ${settled ? mm(this.recentMax) : '    …'} mm   AC ≤ 20 mm`;
  }
}
