// FakeNetClient: the agreed NetClient shape over a local loopback (design §10 `?offline=1`, M3 until mmo-shard's client
// lands). The hero goes through OfflineShard (SHARD rules 1–5 via MOTOR's InputQueue). Bots are server-side MOTOR walkers
// replicated the way SHARD does (#1615/#1616): a motion segment only when extrapolation would err beyond the tolerance;
// grounded-on-terrain segments carry no height; heading sent past 2°. A dev harness, never a second server.

import { defaultParams, MoveMode, type MotorParams, type MotorWorld, type MoveInput, type MoverState, newResult, newState, step } from '@mmorpg/motor';
import { RemoteTrack } from '../sim/remote-track';
import type { CorrectionSink, HeightAt, LoginInfo, NetClient, NetStats, RemoteInfo, RemoteSample, RemoteSet } from './net-client';
import { OfflineShard, type SelfState } from './offline';

interface Bot {
  info: RemoteInfo;
  s: MoverState;
  input: MoveInput;
  home: { x: number; z: number };
  /** Last segment sent: what the client extrapolates. */
  seg: { t: number; x: number; y: number; z: number; vx: number; vy: number; vz: number; grounded: boolean };
  sentHeading: number;
  track: RemoteTrack;
}

type Delivery = () => void;

export interface FakeNetOptions {
  bots: number;
  lagTicks: number;
  lossPct: number;
  /** Motion tolerance (m) before a new segment is sent (#1615: 0.2 m near is the first candidate). */
  toleranceM: number;
  /** Clock in ms (R9). Default performance.now. */
  now?: () => number;
}

function hash01(n: number): number {
  let h = Math.imul(n ^ 0x9e3779b9, 0x85ebca6b);
  h = Math.imul(h ^ (h >>> 13), 0xc2b2ae35);
  return ((h ^ (h >>> 16)) >>> 0) / 2 ** 32;
}

export class FakeNetClient implements NetClient {
  readonly login: LoginInfo;
  readonly stats: NetStats = { bytesIn: 0, bytesOut: 0, segmentsIn: 0 };
  readonly rttMs: number;
  onCorrection: CorrectionSink | null = null;
  private readonly shard: OfflineShard;
  private readonly bots: Bot[] = [];
  private readonly byId = new Map<number, Bot>();
  private readonly inbox: { at: number; f: Delivery }[] = [];
  private readonly entered: number[] = [];
  private readonly left: number[] = [];
  private selfCb: ((m: Readonly<SelfState>) => void) | null = null;
  private tick = 0;
  private tickAtMs = NaN;
  private readonly r = newResult();
  private readonly p: MotorParams;
  readonly remotes: RemoteSet;

  constructor(
    private readonly world: MotorWorld,
    spawn: MoverState,
    private readonly terrainAt: HeightAt,
    private readonly o: FakeNetOptions,
  ) {
    this.p = defaultParams();
    this.shard = new OfflineShard(world, spawn, 0, o.lagTicks, o.lossPct, this.p);
    this.rttMs = 2 * o.lagTicks * this.p.dt * 1000;
    this.login = { entityId: 1, serverTick: 0, tickRate: 1 / this.p.dt, motorParams: this.p, bundleId: '', build: '', catalogue: 0 };
    for (let i = 0; i < o.bots; i++) this.addBot(1000 + i, spawn);
    const self = this;
    this.remotes = {
      get entered() {
        return self.entered;
      },
      get left() {
        return self.left;
      },
      info: (id) => this.byId.get(id)?.info,
      sample: (id: number, tick: number, heightAt: HeightAt, out: RemoteSample) => this.byId.get(id)?.track.sample(tick, heightAt, out) ?? false,
      ids: () => this.byId.keys(),
    };
  }

  private addBot(id: number, near: MoverState): void {
    const a = hash01(id) * Math.PI * 2;
    const d = 6 + 50 * hash01(id * 7);
    const s = newState();
    s.x = Math.fround(near.x + Math.cos(a) * d);
    s.z = Math.fround(near.z + Math.sin(a) * d);
    const h = this.terrainAt(s.x, s.z);
    s.y = Math.fround((Number.isNaN(h) ? near.y : h) + 0.5);
    const bot: Bot = {
      info: { id, kind: 1, name: `bot${id}`, appearanceSeed: id },
      s,
      input: { forward: 0, strafe: 0, buttons: 0, fx: 0, fz: -1 },
      home: { x: s.x, z: s.z },
      seg: { t: -1, x: 0, y: 0, z: 0, vx: 0, vy: 0, vz: 0, grounded: false },
      sentHeading: NaN,
      track: new RemoteTrack(this.p.dt),
    };
    this.bots.push(bot);
    // Enter arrives after the one-way lag, like every server message.
    this.deliver(() => {
      this.byId.set(id, bot);
      this.entered.push(id);
    });
  }

  sendMove(seq: number, input: MoveInput): boolean {
    this.shard.send(seq, input);
    this.stats.bytesOut += 15;
    return true;
  }

  onSelf(cb: (m: Readonly<SelfState>) => void): void {
    this.selfCb = cb;
  }

  serverTickAt(nowMs: number): number {
    if (Number.isNaN(this.tickAtMs)) return this.tick;
    // The client sees the server tick one-way lag late.
    return this.tick - this.o.lagTicks + Math.min(1, (nowMs - this.tickAtMs) / (this.p.dt * 1000));
  }

  renderTickAt(nowMs: number): number {
    return this.serverTickAt(nowMs) - 2; // the loopback has no jitter: 2 ticks hold the next segment
  }

  /** One client tick = one server tick here (same clock, one process). */
  ackChanges(): void {
    this.entered.length = 0;
    this.left.length = 0;
  }

  pump(): void {
    this.tick++;
    this.tickAtMs = (this.o.now ?? (() => performance.now()))();
    this.shard.tick();
    this.shard.receive((m) => {
      this.stats.bytesIn += 46;
      this.selfCb?.(m);
    });
    for (const b of this.bots) this.stepBot(b);
    while (this.inbox.length > 0 && this.inbox[0]!.at <= this.tick) this.inbox.shift()!.f();
  }

  private deliver(f: Delivery): void {
    this.inbox.push({ at: this.tick + this.o.lagTicks, f });
  }

  /** Server side of one bot: wander around home, MOTOR step, replicate by tolerance. */
  private stepBot(b: Bot): void {
    const s = b.s;
    const id = b.info.id;
    const phase = Math.floor((this.tick + id * 13) / 90);
    const walking = hash01(id * 31 + phase) > 0.3;
    const dx = b.home.x - s.x;
    const dz = b.home.z - s.z;
    const far = dx * dx + dz * dz > 30 * 30;
    const a = far ? Math.atan2(-dx, -dz) : hash01(id * 17 + phase) * Math.PI * 2;
    b.input.forward = walking || far ? 1 : 0;
    b.input.buttons = (walking && hash01(id + phase * 3) > 0.5 ? 1 : 0) | (hash01(id * 5 + this.tick) < 0.003 ? 2 : 0);
    b.input.fx = Math.fround(-Math.sin(a));
    b.input.fz = Math.fround(-Math.cos(a));
    step(this.world, this.p, s, b.input, this.r);

    // Extrapolation error of the last segment sent vs the true state.
    const sg = b.seg;
    const t = (this.tick - sg.t) * this.p.dt;
    const terrain = this.terrainAt(s.x, s.z);
    const grounded = s.mode === MoveMode.Ground && !Number.isNaN(terrain) && Math.abs(s.y - terrain) <= 0.01;
    const ex = sg.x + sg.vx * t - s.x;
    const ez = sg.z + sg.vz * t - s.z;
    const ey = grounded && sg.grounded ? 0 : sg.y + sg.vy * t - s.y;
    const err = Math.sqrt(ex * ex + ey * ey + ez * ez);
    const modeChanged = b.track.mode !== s.mode;
    if (sg.t < 0 || err > this.o.toleranceM || grounded !== sg.grounded || modeChanged) {
      const seg = { t: this.tick, x: s.x, y: grounded ? 0 : s.y, z: s.z, vx: s.vx, vy: grounded ? 0 : s.vy, vz: s.vz, grounded };
      b.seg = seg;
      const mode = s.mode;
      this.deliver(() => {
        const jump = b.track.pushSegment(seg.t, seg.x, seg.y, seg.z, seg.vx, seg.vy, seg.vz, seg.grounded);
        if (b.track.segments > 1) this.onCorrection?.(id, jump);
        b.track.mode = mode;
        this.stats.segmentsIn++;
        this.stats.bytesIn += 26;
      });
    }
    // Heading: sent past 2° (engine Heading transform, 10 bits).
    const psi = Math.atan2(-s.fx, -s.fz);
    let d = psi - b.sentHeading;
    d -= Math.round(d / (2 * Math.PI)) * 2 * Math.PI;
    if (Number.isNaN(b.sentHeading) || Math.abs(d) > (2 * Math.PI) / 180) {
      b.sentHeading = psi;
      const tick = this.tick;
      const q = Math.round((psi / (2 * Math.PI)) * 1024) * ((2 * Math.PI) / 1024);
      this.deliver(() => {
        b.track.pushHeading(tick, q);
        this.stats.bytesIn += 4;
      });
    }
  }

  close(): void {}
}
