// RealNetClient: CLINT's NetClient over mmo-shard's @mmorpg/netwk (Typhon Subscriptions SDK). Design §6.
//
// - Acks: SELF's AckSeq (u16) = last input STEPPED, unwrapped; lastSeq (received) is diagnostics only.
// - Seqs: the SDK assigns the MoveCmd seq; the predictor counts its own. The offset is fixed at the first send and every
//   ack is mapped back (a drift would be a protocol bug: counted, never hidden).
// - SELF: an ack-only SELF (hasState false) means "state unchanged": the last full state is re-used.
// - Remotes: keyed by netId (stable across slot reuse); the hero's own slot is skipped.
// - Render tick: newest server tick + elapsed time since its frame arrived; CLINT subtracts its own delay (§4.3).

import type { MotorParams, MoveInput, MoverState } from '@mmorpg/motor';
import { CLOSE_UNKNOWN_TOKEN, login as netLogin, MOTION_CHANGE_BIT, NetClient as SdkClient, segmentEntryAt, sha256Hex, type HeroState, type LoginInfo as SdkLogin, type Remotes } from '@mmorpg/netwk';
import type { CorrectionSink, HeightAt, LoginInfo, NetClient, NetStats, RemoteInfo, RemoteSample, RemoteSet } from './net-client';
import type { SelfState } from './offline';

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
  /** Ack seqs that did not map (SDK seq ≠ predictor seq + offset), and refused sends. Both should stay 0. */
  seqMismatch = 0;
  refused = 0;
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
  private offset = NaN;
  private lastSent = 0;
  private selfCb: ((m: Readonly<SelfState>) => void) | null = null;
  private readonly self: SelfState = {
    ackSeq: 0, serverTick: 0, queueDepth: 0, repeats: 0,
    state: { x: 0, y: 0, z: 0, vx: 0, vy: 0, vz: 0, fx: 0, fz: -1, mode: 0, flags: 0 },
  };
  private latestTick = 0;
  private latestAtMs = NaN;
  private periodMs: number;
  private readonly entered: number[] = [];
  private readonly left: number[] = [];
  private readonly slotOf = new Map<number, number>();
  private readonly infos = new Map<number, RemoteInfo>();
  private readonly pos = new Float64Array(6);
  private sdkRemotes: Remotes | null = null;

  private constructor(sdkLogin: SdkLogin) {
    this.periodMs = 1000 / sdkLogin.tickRateHz;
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
  static async connect(l: SdkLogin, loaded: { bundleId: string; build: string; catalogue: number }, heightAt: HeightAt): Promise<RealNetClient> {
    const c = new RealNetClient(l);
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

  sendMove(seq: number, input: MoveInput): void {
    // Tick-path call: must never throw (an exception escaping the frame stops Babylon's render loop for good). While the
    // SDK is between sessions it throws "the connection is not open"; that tick's input is simply not sent.
    let s: number;
    try {
      s = this.sdk.sendMove(input);
    } catch {
      this.refused++;
      return;
    }
    if (s < 0) {
      this.refused++;
      return;
    }
    this.lastSent = s;
    if (Number.isNaN(this.offset)) this.offset = s - seq;
    else if (s - seq !== this.offset) this.seqMismatch++;
    this.stats.bytesOut += 15;
  }

  onSelf(cb: (m: Readonly<SelfState>) => void): void {
    this.selfCb = cb;
  }

  /** The SDK delivers frames from the socket; nothing to drive per tick. Change lists are cleared by the consumer's sync. */
  pump(): void {
    this.stats.bytesIn = this.sdk.bytesIn;
  }

  serverTickAt(nowMs: number): number {
    if (Number.isNaN(this.latestAtMs)) return this.latestTick;
    return this.latestTick + Math.min(2, (nowMs - this.latestAtMs) / this.periodMs);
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
    this.offset = NaN;
    this.lastSent = 0;
    for (const id of this.slotOf.keys()) this.left.push(id);
    this.slotOf.clear();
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
      this.latestAtMs = performance.now();
    }
    // Nothing sent yet on this session, or a new session not yet rebound by the app: no seq to compare.
    if (Number.isNaN(this.offset) || !this.spawn || this.session) return;
    const m = this.self;
    // Reconcile on the last input actually STEPPED (AckSeq, a u16 in the state's own block), never on lastSeq (received).
    // Unwrapped against the last SDK seq sent: the true ack is at most 2^15 behind it.
    const sent = this.lastSent;
    const full = sent - ((sent - h.ackSeq) & 0xffff);
    m.ackSeq = full - this.offset;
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
        this.infos.delete(id);
        this.left.push(id);
      }
    }
    for (let i = 0; i < s.enteredCount; i++) {
      const slot = s.entered[i]!;
      const id = s.netIds[slot]!;
      if (id === 0 || id === r.heroNetId) continue;
      this.slotOf.set(id, slot);
      this.infos.set(id, { id, kind: r.kindOf(slot), name: r.nameOf(slot), appearanceSeed: r.appearanceSeedOf(slot) });
      this.entered.push(id);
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
      const jump = Math.hypot(q[0]! - ax, q[2]! - az);
      if (Number.isFinite(jump)) this.onCorrection(id, jump);
    }
  }

  private sample(id: number, tick: number, _h: HeightAt, out: RemoteSample): boolean {
    const r = this.sdkRemotes;
    const slot = this.slotOf.get(id);
    if (!r || slot === undefined) return false;
    const t = Math.floor(tick);
    r.positionAt(slot, t, tick - t, this.pos);
    const p = this.pos;
    if (Number.isNaN(p[0]!)) return false;
    out.x = p[0]!;
    out.y = p[1]!;
    out.z = p[2]!;
    out.vx = p[3]!;
    out.vz = p[5]!;
    out.heading = r.yawOf(slot);
    out.mode = r.modeOf(slot);
    out.mounted = r.mountedOf(slot);
    return true;
  }
}
