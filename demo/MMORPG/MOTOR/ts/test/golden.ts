// Twin of Mmorpg.Motor.Tests/Golden.cs: the scripted walker, record layout and hashing (README §5).
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { loadFixture as load, type FixtureJson } from '../sources/terra';
import { step } from '../src/motor';
import { MoveButtons, MoveMode, MoverFlags, defaultParams, newResult, newState, type MoveInput, type MoverState, type StepResult } from '../src/types';
import type { MotorWorld } from '../src/world';

export const GOLDEN = join(dirname(fileURLToPath(import.meta.url)), '..', '..', 'golden');
export const RECORD_BYTES = 36;
export const CHECKPOINT_EVERY = 1000;

export interface Vector {
  name: string;
  fixture: string;
  start: [number, number];
  center: [number, number];
  radius: number;
  steps: number;
  seed: number;
  period: number;
  doorsOpen?: number[];
  runForward?: number;
  mounted?: boolean;
  sha256?: string;
  checkpoints?: Record<string, string>;
}

export function readVector(name: string): Vector {
  return JSON.parse(readFileSync(join(GOLDEN, 'vectors', name + '.json'), 'utf8')) as Vector;
}

export function fileBuffer(path: string): ArrayBuffer {
  const b = readFileSync(path);
  return b.buffer.slice(b.byteOffset, b.byteOffset + b.byteLength) as ArrayBuffer;
}

export async function loadFixture(name: string): Promise<MotorWorld> {
  const dir = join(GOLDEN, 'fixtures', name);
  const json = JSON.parse(readFileSync(join(dir, 'fixture.json'), 'utf8')) as FixtureJson;
  return load(json, async (file) => fileBuffer(join(dir, file)));
}

export function start(world: MotorWorld, v: Vector): MoverState {
  const hit = { y: 0, nx: 0, ny: 0, nz: 0 };
  const y = world.groundAt(v.start[0], v.start[1], hit) ? hit.y + 2 : 2;
  const s = newState();
  s.x = Math.fround(v.start[0]);
  s.y = Math.fround(y);
  s.z = Math.fround(v.start[1]);
  s.fx = 0;
  s.fz = -1;
  s.mode = MoveMode.Air;
  s.flags = v.mounted ? MoverFlags.Mounted : MoverFlags.None;
  return s;
}

const FORWARD = [-1, 0, 1, 1, 1];
const STRAFE = [-1, 0, 0, 1];

class Walker {
  private rng: number;
  private forward = 0;
  private strafe = 0;
  private walk = false;
  private fx = 0;
  private fz = -1;
  private readonly input: MoveInput = { forward: 0, strafe: 0, buttons: 0, fx: 0, fz: -1 };

  constructor(private readonly v: Vector) {
    this.rng = v.seed >>> 0;
  }

  next(stepNo: number, s: MoverState): MoveInput {
    if (stepNo % this.v.period === 1) {
      this.forward = FORWARD[this.rand() % 5]!;
      this.strafe = STRAFE[this.rand() % 4]!;
      this.walk = this.rand() % 8 === 0;
      this.fx = unit(this.rand());
      this.fz = unit(this.rand());
    }
    const dx = this.v.center[0] - s.x;
    const dz = this.v.center[1] - s.z;
    if (dx * dx + dz * dz > this.v.radius * this.v.radius) {
      this.fx = Math.fround(dx);
      this.fz = Math.fround(dz);
      this.forward = 1;
      this.strafe = 0;
    }
    const jump = this.rand() % 64 === 0;
    const i = this.input;
    i.forward = this.forward;
    i.strafe = this.strafe;
    i.buttons = (this.walk ? MoveButtons.Walk : 0) | (jump ? MoveButtons.Jump : 0);
    i.fx = this.fx;
    i.fz = this.fz;
    return i;
  }

  private rand(): number {
    let x = this.rng;
    x = (x ^ (x << 13)) >>> 0;
    x = (x ^ (x >>> 17)) >>> 0;
    x = (x ^ (x << 5)) >>> 0;
    this.rng = x;
    return x;
  }
}

function unit(r: number): number {
  return Math.fround((r / 4294967296.0) * 2 - 1);
}

export function writeRecord(dv: DataView, s: MoverState, flags = 0): void {
  dv.setFloat32(0, s.x, true);
  dv.setFloat32(4, s.y, true);
  dv.setFloat32(8, s.z, true);
  dv.setFloat32(12, s.vx, true);
  dv.setFloat32(16, s.vy, true);
  dv.setFloat32(20, s.vz, true);
  dv.setFloat32(24, s.fx, true);
  dv.setFloat32(28, s.fz, true);
  dv.setUint8(32, s.mode);
  dv.setUint8(33, s.flags);
  dv.setUint16(34, flags, true);
}

export function doorBits(ids: number[] | undefined): Uint32Array {
  if (!ids || ids.length === 0) return new Uint32Array(0);
  const bits = new Uint32Array((Math.max(...ids) >> 5) + 1);
  for (const id of ids) bits[id >> 5] = (bits[id >> 5]! | (1 << (id & 31))) >>> 0;
  return bits;
}

/** Runs a vector recording every input and state (after the harness respawn), for the replay test. */
export function record(v: Vector, world: MotorWorld): { inputs: MoveInput[]; states: MoverState[] } {
  const p = defaultParams();
  if (v.runForward) p.runForward = v.runForward;
  const doors = doorBits(v.doorsOpen);
  const st = start(world, v);
  const s: MoverState = { ...st };
  const w = new Walker(v);
  const r = newResult();
  const inputs: MoveInput[] = [{ forward: 0, strafe: 0, buttons: 0, fx: 0, fz: -1 }];
  const states: MoverState[] = [{ ...s }];
  for (let n = 1; n <= v.steps; n++) {
    const input = { ...w.next(n, s) };
    inputs.push(input);
    step(world, p, s, input, r, doors);
    if ((s.flags & MoverFlags.Fell) !== 0) Object.assign(s, st);
    states.push({ ...s });
  }
  return { inputs, states };
}

export type Observer = (stepNo: number, s: MoverState, r: StepResult) => void;

export function run(v: Vector, world: MotorWorld, observe?: Observer): { sha: string; checkpoints: Record<string, string> } {
  const p = defaultParams();
  if (v.runForward) p.runForward = v.runForward;
  const doors = doorBits(v.doorsOpen);
  const st = start(world, v);
  const s: MoverState = { ...st };
  const w = new Walker(v);
  const r = newResult();
  const hash = createHash('sha256');
  const checkpoints: Record<string, string> = {};
  const rec = new Uint8Array(RECORD_BYTES);
  const dv = new DataView(rec.buffer);
  for (let n = 1; n <= v.steps; n++) {
    step(world, p, s, w.next(n, s), r, doors);
    observe?.(n, s, r);
    if ((s.flags & MoverFlags.Fell) !== 0) Object.assign(s, st);
    writeRecord(dv, s, r.flags);
    hash.update(rec);
    if (n % CHECKPOINT_EVERY === 0) checkpoints[String(n)] = Buffer.from(rec).toString('hex');
  }
  return { sha: hash.digest('hex'), checkpoints };
}
