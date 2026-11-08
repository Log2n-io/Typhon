// RealNetClient: CLINT's NetClient over mmo-shard's @mmorpg/netwk (Typhon Subscriptions SDK). Design §6.
//
// - Acks: SELF's AckSeq (u16) = last input STEPPED; lastSeq (received) is diagnostics only.
// - Seqs: the SDK numbers MoveCmds with a wrapping u16; the predictor counts its own. AckMapper keeps one unwrapped copy
//   and the offset (review M4 #1). Only accepted sends are predicted, so the counters move together (#4).
// - SELF: an ack-only SELF (hasState false) means "state unchanged": the last full state is re-used.
// - Remotes: keyed by netId (stable across slot reuse); the hero's own slot is skipped.
// - Render tick: newest server tick + elapsed time since its frame arrived; CLINT subtracts its own delay (§4.3).

import type { MotorParams, MoveInput, MoverState } from '@mmorpg/motor';
import { CLOSE_UNKNOWN_TOKEN, login as netLogin, MOTION_CHANGE_BIT, NetClient as SdkClient, segmentEntryAt, sha256Hex, type HeroState, type LoginInfo as SdkLogin, type Remotes } from '@mmorpg/netwk';
import type { CorrectionSink, HeightAt, LoginInfo, NetClient, NetStats, RemoteInfo, RemoteSample, RemoteSet } from './net-client';
import { AckMapper } from './ack-mapper';
import type { SelfState } from './offline';
import { RemoteTrack } from '../sim/remote-track';
import { ServerClock } from '../sim/server-clock';

/** C# MotorParams JSON (PascalCase) → MOTOR TS params (camelCase). Same values (MOTOR README §1). */
export function motorParamsFromJson(json: string): MotorParams {
  const src = JSON.parse(json) as Record<string, number>;
  const out: Record<string, number> = {};
  for (const [k, v] of Object.entries(src)) out[k.charAt(0).toLowerCase() + k.slice(1)] = v;
  return out as unknown as MotorParams;
}

/**
 * Logs in through the page origin (/auth proxied to the shard). The socket also goes through the page origin (/ws proxied):
 * an absolute wsUrl naming the shard's own host would make a LAN browser dial its own localhost.
 */
export async function loginShard(baseUrl: string, name: string): Promise<SdkLogin> {
  const l = await netLogin(baseUrl, name);
  const page = new URL(baseUrl);
  const ws = new URL(l.wsUrl, baseUrl);
  ws.protocol = page.protocol === 'https:' ? 'wss:' : 'ws:';
  ws.host = page.host;
  return { ...l, wsUrl: ws.href };
}

export class RealNetClient implements NetClient {
  readonly login: LoginInfo;
  readonly stats: NetStats = { bytesIn: 0, bytesOut: 0, segmentsIn: 0 };
  onCorrection: CorrectionSink | null = null;
  /** Sends not accepted (no open session, refused). The tick is then not predicted. */
  refused = 0;
  /** SDK seqs that did not follow by exactly one (a protocol drift; should stay 0). */
  get seqMismatch(): number {
    return this.acks.mismatches;
  }
  /** Set when the session closed (the SDK never reconnects on its own: the app does, with a new client). */
  closed: { code: number; reason: string } | null = null;
  /**
   * A later session started (the SDK resumed after a link drop, or the token was not honoured): its kind and first hero
   * state. The app rebinds prediction and remotes on it, then clears it. Same client object: nothing else changes.
   */
  session: { kind: 'resumed' | 'new'; spawn: MoverState } | null = null;
  /** The first full hero state (spawn), once SELF has delivered it. */
  spawn: MoverState | null = null;
  readonly remotes: RemoteSet;

  private sdk!: SdkClient;
  private readonly acks = new AckMapper();
  /**
   * Per remote: its motion segments and heading history, copied from the SDK ring as they arrive, evaluated by CLINT
   * (newest segment's extrapolation, no one-tick crossing: every correction becomes a discontinuity RemoteBlend glides).
   */
  private readonly tracks = new Map<number, RemoteTrack>();
  private selfCb: ((m: Readonly<SelfState>) => void) | null = null;
  private readonly self: SelfState = {
    ackSeq: 0, serverTick: 0, queueDepth: 0, repeats: 0,
    state: { x: 0, y: 0, z: 0, vx: 0, vy: 0, vz: 0, fx: 0, fz: -1, mode: 0, flags: 0 },
  };
  private latestTick = 0;
  /** Smooth render clock (arrival jitter filtered): remotes are evaluated on it. */
  private readonly clock: ServerClock;
  private periodMs: number;
  private readonly entered: number[] = [];
  private readonly left: number[] = [];
  private readonly slotOf = new Map<number, number>();
  /** Live remote ids, dense (per-frame loops iterate this, not the Map: no entry-pair allocation). */
  private readonly liveIds: number[] = [];
  private readonly infos = new Map<number, RemoteInfo>();
  private readonly pos = new Float64Array(6);
  private sdkRemotes: Remotes | null = null;

  private constructor(sdkLogin: SdkLogin, private readonly now: () => number) {
    this.periodMs = 1000 / sdkLogin.tickRateHz;
    this.clock = new ServerClock(this.periodMs);
    this.login = {
      entityId: 0,
      serverTick: 0,
      tickRate: sdkLogin.tickRateHz,
      motorParams: motorParamsFromJson(sdkLogin.motorParams),
      bundleId: sdkLogin.bundleId,
      build: sdkLogin.bundleBuild,
      catalogue: sdkLogin.catalogueVersion,
    };
    const self = this;
    this.remotes = {
      get entered() {
        return self.entered;
      },
      get left() {
        return self.left;
      },
      info: (id) => this.infos.get(id),
      sample: (id, tick, h, out) => this.sample(id, tick, h, out),
      ids: () => this.slotOf.keys(),
    };
  }

  /**
   * Connects with what this client actually loaded; the SDK refuses any bundle / catalogue / MotorParams mismatch (and a
   * stale generated catalog).
   */
  static async connect(
    l: SdkLogin,
    loaded: { bundleId: string; build: string; catalogue: number },
    heightAt: HeightAt,
    now: () => number = () => performance.now(),
  ): Promise<RealNetClient> {
    const c = new RealNetClient(l, now);
    c.sdk = await SdkClient.connect({
      login: l,
      loaded: { bundleId: loaded.bundleId, bundleBuild: loaded.build, catalogueVersion: loaded.catalogue, motorParamsHash: await sha256Hex(l.motorParams) },
      heightAt,
      onSelf: (h) => c.onSdkSelf(h),
      onFrame: (r) => c.onSdkFrame(r),
      // Link drops are resumed by the SDK with the WELCOME token (same body, no ghost). onClosed fires only when resume is
      // over: CLOSE_UNKNOWN_TOKEN (grace expired / shard restarted) → the app logs in again; 1000 = our close().
      reconnect: 'resume',
      onSession: (kind, h) => c.onSdkSession(kind, h),
      onClosed: (code, reason) => {
        if (code !== 1000) console.warn(`[CLINT] shard session over ${code}${code === CLOSE_UNKNOWN_TOKEN ? ' (unknown token: new login)' : ''} ${reason}`);
        c.closed = { code, reason };
      },
    });
    return c;
  }

  sendMove(seq: number, input: MoveInput): boolean {
    // Tick-path call: never throws (an exception escaping the frame stops Babylon's render loop). Between sessions the SDK
    // answers SEND_NOT_CONNECTED; a session pending its rebind (first SELF seen, app not yet rebound) sends nothing either.
    if (this.session) {
      this.refused++;
      return false;
    }
    let s: number;
    try {
      s = this.sdk.sendMove(input);
    } catch {
      s = -1;
    }
    if (s < 0) {
      this.refused++;
      return false;
    }
    this.acks.onSent(s, seq);
    this.stats.bytesOut += 15;
    return true;
  }

  onSelf(cb: (m: Readonly<SelfState>) => void): void {
    this.selfCb = cb;
  }

  /** The SDK delivers frames from the socket; nothing to drive per tick. Change lists are cleared by the consumer's sync. */
  pump(): void {
    this.stats.bytesIn = this.sdk.bytesIn;
  }

  serverTickAt(nowMs: number): number {
    const t = this.clock.at(nowMs);
    return Number.isNaN(t) ? this.latestTick : t;
  }

  /**
   * The SDK's adaptive render clock (what SWG renders remotes on): its delay tracks arrival jitter so the segment due next
   * is already held, and it advances smoothly between frames.
   */
  renderTickAt(nowMs: number): number {
    const c = this.sdk.clock;
    c.update(nowMs);
    return c.renderTick + c.renderFrac;
  }

  get rttMs(): number {
    return this.sdk.rttMs;
  }

  ackChanges(): void {
    this.entered.length = 0;
    this.left.length = 0;
  }

  close(): void {
    this.sdk.close();
  }

  /** A later session's first SELF: seq and AckSeq restart, every remote leaves (the store re-enters what is in interest). */
  private onSdkSession(kind: 'resumed' | 'new', h: Readonly<HeroState>): void {
    this.acks.reset();
    this.tracks.clear();
    for (const id of this.slotOf.keys()) this.left.push(id);
    this.slotOf.clear();
    this.liveIds.length = 0;
    this.infos.clear();
    this.session = {
      kind,
      spawn: { x: h.x, y: h.y, z: h.z, vx: h.vx, vy: h.vy, vz: h.vz, fx: h.fx, fz: h.fz, mode: h.mode, flags: h.flags },
    };
  }

  private onSdkSelf(h: Readonly<HeroState>): void {
    const st = this.self.state;
    if (h.hasState) {
      st.x = h.x;
      st.y = h.y;
      st.z = h.z;
      st.vx = h.vx;
      st.vy = h.vy;
      st.vz = h.vz;
      st.fx = h.fx;
      st.fz = h.fz;
      st.mode = h.mode;
      st.flags = h.flags;
      if (!this.spawn) this.spawn = { ...st };
    }
    if (h.serverTick > this.latestTick) {
      this.latestTick = h.serverTick;
      this.clock.onTick(h.serverTick, this.now());
    }
    // Nothing sent yet on this session, or a new session not yet rebound by the app: no seq to compare.
    if (!this.acks.started || !this.spawn || this.session) return;
    const m = this.self;
    // Reconcile on the last input actually STEPPED (AckSeq, a u16 in the state's own block), never on lastSeq (received).
    const ack = this.acks.toPredictor(h.ackSeq);
    if (!(ack >= 0)) return; // an ack from before this session's first send
    m.ackSeq = ack;
    m.serverTick = h.serverTick;
    m.queueDepth = h.queueDepth;
    m.repeats = h.repeats;
    this.selfCb?.(m);
  }

  private onSdkFrame(r: Remotes): void {
    this.sdkRemotes = r;
    const s = r.store;
    for (let i = 0; i < s.leftCount; i++) {
      const id = s.left[i]!;
      if (this.slotOf.delete(id)) {
        const i = this.liveIds.indexOf(id);
        this.liveIds[i] = this.liveIds[this.liveIds.length - 1]!;
        this.liveIds.pop();
        this.infos.delete(id);
        this.tracks.delete(id);
        this.left.push(id);
      }
    }
    for (let i = 0; i < s.enteredCount; i++) {
      const slot = s.entered[i]!;
      const id = s.netIds[slot]!;
      if (id === 0 || id === r.heroNetId) continue;
      if (!this.slotOf.has(id)) this.liveIds.push(id);
      this.slotOf.set(id, slot);
      this.infos.set(id, { id, kind: r.kindOf(slot), name: r.nameOf(slot), appearanceSeed: r.appearanceSeedOf(slot) });
      this.tracks.set(id, new RemoteTrack(this.periodMs / 1000));
      this.entered.push(id);
    }
    // Heading history: the SDK holds only the current yaw. Record each change at the newest tick, so the heading is sampled
    // at the render tick like the position (review M4: it led the position by the interpolation delay).
    for (let i = 0; i < this.liveIds.length; i++) {
      const id = this.liveIds[i]!;
      const slot = this.slotOf.get(id)!;
      const tr = this.tracks.get(id)!;
      const yaw = r.yawOf(slot);
      if (tr.lastHeading !== yaw) tr.pushHeading(this.latestTick, yaw);
      this.ingest(s, slot, tr);
    }
    // New motion segments: the visible correction each causes = the jump between the previous segment extrapolated to the
    // new segment's start tick and the new start (#1615 tolerance check). The start tick is read from the SDK's ring.
    const q = this.pos;
    for (let i = 0; i < s.updatedCount; i++) {
      const slot = s.updated[i]!;
      if ((s.updateMask[slot]! & MOTION_CHANGE_BIT) === 0) continue;
      this.stats.segmentsIn++;
      const id = s.netIds[slot]!;
      if (!this.onCorrection || id === r.heroNetId || !this.slotOf.has(id)) continue;
      const entry = segmentEntryAt(s, slot, Number.MAX_SAFE_INTEGER);
      const t0 = s.motionU32[(slot * s.motionRecordBytes) / 4 + entry]!;
      r.positionAt(slot, t0 - 1, 0.999999, q);
      const ax = q[0]!;
      const az = q[2]!;
      r.positionAt(slot, t0, 0, q);
      const dx = q[0]! - ax;
      const dz = q[2]! - az;
      const jump = Math.sqrt(dx * dx + dz * dz);
      if (Number.isFinite(jump)) this.onCorrection(id, jump);
    }
  }

  /**
   * Copies the slot's segments newer than the track's newest, oldest first, from the SDK ring. Velocities there are per
   * TICK (engine motion codec): ×tick rate → m/s. A grounded segment carries no height (NaN, #1616).
   */
  private ingest(s: Remotes['store'], slot: number, tr: RemoteTrack): void {
    const b8 = slot * s.motionRecordBytes;
    const count = s.motionU8[b8 + s.motionCountOffset]!;
    const head = s.motionU8[b8 + s.motionHeadOffset]!;
    const hist = s.segmentHistory;
    const b32 = b8 / 4;
    const rate = this.login.tickRate;
    for (let i = count - 1; i >= 0; i--) {
      const entry = (head - i + hist) % hist;
      const t0 = s.motionU32[b32 + entry]!;
      if (t0 <= tr.newestT0) continue;
      const o = s.segmentOffset(slot, entry);
      const f = s.motionF64;
      const y = f[o + 1]!;
      tr.pushSegment(t0, f[o]!, Number.isNaN(y) ? 0 : y, f[o + 2]!, f[o + 3]! * rate, f[o + 4]! * rate, f[o + 5]! * rate, Number.isNaN(y));
    }
  }

  private sample(id: number, tick: number, h: HeightAt, out: RemoteSample): boolean {
    const r = this.sdkRemotes;
    const slot = this.slotOf.get(id);
    const tr = this.tracks.get(id);
    if (!r || slot === undefined || !tr || !tr.sample(tick, h, out)) return false;
    out.mode = r.modeOf(slot);
    out.mounted = r.mountedOf(slot);
    return true;
  }
}
