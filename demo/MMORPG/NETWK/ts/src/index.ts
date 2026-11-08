// @mmorpg/netwk — slice-1 client of the shard (SHARD README §3–4). A thin layer over @typhondb/client: the wire is the engine's, the contract is
// generated (src/gen, from NETWK/catalog.json), and this file only composes connection, frame applier, typed command queue, ping and clock.
import {
  Clock,
  CommandQueue,
  FrameApplier,
  PingScheduler,
  ReconnectingClient,
  evaluateSlot,
  segmentEntryAt,
  type ArchetypeStore,
  type Connection,
  type ConnectionClose,
  type HeightAt,
  type SessionInfo,
} from '@typhondb/client';
import { commands, decoders } from './gen/catalog.gen.js';

export { segmentEntryAt, type ArchetypeStore, type HeightAt };

// Re-exported so a client depends on @mmorpg/netwk only (HUD segment counts read the update mask's motion bit).
export { MOTION_CHANGE_BIT } from '@typhondb/client';

/** One client tick of input = one MOTOR step on the server (rules 1–5, SHARD README §3.2). Same fields as MOTOR's MoveInput. */
export interface MoveInput {
  forward: number;
  strafe: number;
  buttons: number;
  fx: number;
  fz: number;
}

/** The shard's `POST /auth/login` reply: what the client must load to step bit-identically (MOTOR params, world bundle, ASSET catalogue). */
export interface LoginInfo {
  token: string;
  wsUrl: string;
  tickRateHz: number;
  /** MOTOR's MotorParams as JSON (field names as in C#); step with exactly these. */
  motorParams: string;
  motorParamsHash: string;
  bundleId: string;
  bundleBuild: string;
  /** The ASSET catalogue the shard's colliders came from: `catalogue-<N>.json`. */
  catalogueVersion: number;
}

/** What this client actually loaded. A mismatch with the login reply refuses the connect: prediction would diverge silently otherwise. */
export interface LoadedWorld {
  bundleId: string;
  bundleBuild: string;
  catalogueVersion: number;
  /** Hex SHA-256 of the MotorParams JSON the client steps with (the login's own JSON, unless the client overrides it). */
  motorParamsHash: string;
}

/** The hero's authoritative state from SELF (owner section), exact f32 values. Reused: copy what must survive the callback. */
export interface HeroState {
  x: number;
  y: number;
  z: number;
  vx: number;
  vy: number;
  vz: number;
  fx: number;
  fz: number;
  mode: number;
  flags: number;
  /**
   * Seq of the last input the server actually STEPPED: this state is the state after it. Reconcile on THIS: replay your inputs with seq > ackSeq.
   * (The server queues inputs by the input rule, so the engine's lastSeq can be ahead of the state by the queue depth.)
   */
  ackSeq: number;
  /** The engine's: highest seq drained into a tick (received), not necessarily stepped. Diagnostics only. */
  lastSeq: number;
  /** The frame's tick. */
  serverTick: number;
  /** Inputs left queued on the server after this tick's consume (drives the input lead). */
  queueDepth: number;
  /** Cumulative rule-2 repeats (queue empty). */
  repeats: number;
  /** True once the owner state has been received at least once. */
  hasState: boolean;
}

export interface NetClientOptions {
  /** From {@link login}. */
  login: LoginInfo;
  /** What the client loaded; compared with the login before connecting. */
  loaded: LoadedWorld;
  /** Terrain height (x, z) for ground-clamped remotes (#1616): MotorWorld.groundAt inside the collider window, TERRA's beyond. */
  heightAt: HeightAt;
  /** Called after each SELF that changed the hero. The state object is reused. */
  onSelf?: (hero: Readonly<HeroState>) => void;
  /** Called after every applied frame, e.g. to upload remotes' change lists. */
  onFrame?: (remotes: Remotes) => void;
  /**
   * 'resume' (recommended): after a link drop the SDK reconnects (first attempt ≥ 0.5 s later, doubling to 10 s, 8 attempts) presenting the session's
   * resume token, and the same body comes back. 'none' (default): any close ends the client.
   */
  reconnect?: 'resume' | 'none';
  /**
   * On every session after the first, once its first SELF arrives: 'resumed' = the same body (same entity), 'new' = a different one (the token was not
   * honoured). Either way: reset prediction (the seq counter restarted, ackSeq starts at 0), take the hero from this SELF, rebuild remotes from the
   * store. The same NetClient keeps working.
   */
  onSession?: (kind: 'resumed' | 'new', hero: Readonly<HeroState>) => void;
  /**
   * The client is done: with 'none', on any close; with 'resume', only when reconnecting gave up or cannot help. Codes: 4101 = the shard no longer
   * knows the login token (grace expired and the body retired, or the shard restarted): log in again for a new body. 1000 = closed by close().
   * Others: transport / protocol (see the SDK's CloseCode).
   */
  onClosed?: (code: number, reason: string) => void;
}

/** {@link NetClient.sendMove}: no open session (reconnecting, or closed). Nothing was queued; send the next tick's input as usual. */
export const SEND_NOT_CONNECTED = -2;

/** {@link NetClient.sendMove}: a later session is open but onSession has not fired yet (its first SELF). Nothing was queued; retry next tick. */
export const SEND_SESSION_PENDING = -3;

/** The shard refused the login token: resume is impossible, log in again (SHARD README §5). */
export const CLOSE_UNKNOWN_TOKEN = 4101;

/**
 * POST /auth/login. `baseUrl` is the shard's HTTP origin (e.g. http://localhost:5400), or '' for the page's own origin (a dev server that proxies
 * /auth and /ws). The shard returns `wsUrl` as a path ("/ws"); it is resolved here against the same origin, so LAN browsers dial the right host.
 */
export async function login(baseUrl: string, name: string): Promise<LoginInfo> {
  const r = await fetch(`${baseUrl}/auth/login`, {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ name }),
  });
  if (!r.ok) {
    throw new Error(`login refused: ${r.status} ${await r.text()}`);
  }

  const info = (await r.json()) as LoginInfo;
  if (info.wsUrl.startsWith('/')) {
    const origin = new URL(baseUrl !== '' ? baseUrl : globalThis.location.origin);
    origin.protocol = origin.protocol === 'https:' ? 'wss:' : 'ws:';
    info.wsUrl = new URL(info.wsUrl, origin).toString();
  }

  return info;
}

/** Hex SHA-256 of a string (UTF-8), for {@link LoadedWorld.motorParamsHash}. */
export async function sha256Hex(text: string): Promise<string> {
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(text));
  return [...new Uint8Array(digest)].map((b) => b.toString(16).padStart(2, '0')).join('').toUpperCase();
}

/**
 * Remote players and bots (archetype `Player`), straight from the SDK store: stable slots, per-frame change lists, the raw motion-segment ring
 * (for interpolation at the caller's τ) and the replicated fields. Includes the hero's own slot; skip {@link Remotes.heroNetId}.
 */
export class Remotes {
  readonly store: ArchetypeStore;
  heroNetId = 0;
  private readonly heightAt: HeightAt;
  // Column views, re-fetched whenever the store grows: ArchetypeStore reallocates its columns and bumps `version`, so a view taken once
  // goes stale (mmo-clint found every remote frozen at its early yaw). Checked per call: one integer compare.
  private version = -1;
  private yaw!: Float64Array;
  private mode!: Float64Array;
  private mounted!: Float64Array;
  private kind!: Float64Array;
  private seed!: Float64Array;
  private names!: string[];

  constructor(store: ArchetypeStore, heightAt: HeightAt) {
    this.store = store;
    this.heightAt = heightAt;
    this.refresh();
  }

  private refresh(): void {
    const s = this.store;
    if (s.version === this.version) {
      return;
    }

    this.version = s.version;
    this.yaw = s.field('yaw') as Float64Array;
    this.mode = s.field('mode') as Float64Array;
    this.mounted = s.field('mounted') as Float64Array;
    this.kind = s.field('kind') as Float64Array;
    this.seed = s.field('appearanceSeed') as Float64Array;
    this.names = s.textAt(s.fieldIndex('name'));
  }

  /**
   * Position (and velocity) at render tick `tick` + `frac`, written to `out[offset..]` as x, y, z, vx, vy, vz. Interpolates the slot's segment ring;
   * a grounded segment's y comes from `heightAt` at the evaluated (x, z).
   */
  positionAt(slot: number, tick: number, frac: number, out: Float64Array, offset = 0): void {
    evaluateSlot(this.store, slot, tick, frac, out, offset, this.heightAt);
  }

  /** Facing yaw ψ (MOTOR: f = (−sin ψ, −cos ψ), ψ = 0 faces North). Rendering only. */
  yawOf(slot: number): number {
    this.refresh();
    return this.yaw[slot]!;
  }

  /** MOTOR MoveMode (0 Ground, 1 Air, 2 Swim). */
  modeOf(slot: number): number {
    this.refresh();
    return this.mode[slot]!;
  }

  mountedOf(slot: number): boolean {
    this.refresh();
    return this.mounted[slot]! !== 0;
  }

  /** 0 human, 1 bot (sent on enter). */
  kindOf(slot: number): number {
    this.refresh();
    return this.kind[slot]!;
  }

  appearanceSeedOf(slot: number): number {
    this.refresh();
    return this.seed[slot]!;
  }

  nameOf(slot: number): string {
    this.refresh();
    return this.names[slot] ?? '';
  }
}

/** One shard session: connection, store, typed commands, SELF, clock. */
export class NetClient {
  readonly clock: Clock;
  readonly hero: HeroState = {
    x: 0, y: 0, z: 0, vx: 0, vy: 0, vz: 0, fx: 0, fz: -1, mode: 0, flags: 0,
    ackSeq: 0, lastSeq: 0, serverTick: 0, queueDepth: 0, repeats: 0, hasState: false,
  };

  remotes: Remotes | null = null;
  bytesIn = 0;
  messagesIn = 0;

  private readonly options: NetClientOptions;
  private readonly client: ReconnectingClient;
  private applier: FrameApplier | null = null;
  private queue: CommandQueue | null = null;
  private ping: PingScheduler | null = null;
  private connection: Connection | null = null;
  private selfVersion = -1;
  private sessionPending = false;
  private heroNetId = 0;
  private ownerIndex: Record<string, number> = {};
  private readonly move = { Forward: 0, Strafe: 0, Buttons: 0, Fx: 0, Fz: -1 };

  private constructor(options: NetClientOptions, ready: (c: NetClient) => void, fail: (e: Error) => void) {
    this.options = options;
    this.clock = new Clock({ tickPeriodMs: 1000 / options.login.tickRateHz });
    let welcomed = false;
    const resume = options.reconnect === 'resume';
    this.client = new ReconnectingClient({
      url: options.login.wsUrl,
      kind: 'player',
      token: options.login.token,

      // 'none': a client that silently reconnects can hide divergence, so any close ends it. 'resume': the first retry waits ≥ 0.5 s, so the shard
      // has seen the link die and armed the token (a faster HELLO opens a fresh session instead: engine finding, reported to mmo-typhon).
      maxAttempts: resume ? 8 : 0,
      backoff: { initialMs: 500, maxMs: 10_000, factor: 2 },
      onGiveUp: (close) => {
        if (resume && welcomed) {
          options.onClosed?.(close.code, close.reason);
        }
      },
      handlers: {
        onWelcome: (session, connection) => {
          this.onWelcome(session, connection);
          if (!welcomed) {
            welcomed = true;
            ready(this);
          } else {
            // A later session: prediction restarts; onSession fires on its first SELF, once we know whether it is the same body.
            this.sessionPending = true;
            this.hero.hasState = false;
            this.hero.ackSeq = 0;
            this.selfVersion = -1;
          }
        },
        onTick: (message, recvMs) => this.onTick(message, recvMs),
        onPong: (pong, recvMs) => this.ping?.onPong(pong, recvMs),
        onClose: (close: ConnectionClose) => {
          this.ping?.stop();
          this.queue?.clear();

          // No open session until the next WELCOME: sendMove answers SEND_NOT_CONNECTED instead of reaching a closed socket.
          this.queue = null;
          this.connection = null;
          if (!welcomed) {
            fail(new Error(`connect refused: ${close.code} ${close.reason}`));
            return;
          }

          if (!resume) {
            options.onClosed?.(close.code, close.reason);
          }
        },
      },
    });
  }

  /** Checks the loaded world against the login reply (refuses on any mismatch), then connects. Resolves on WELCOME. */
  static connect(options: NetClientOptions): Promise<NetClient> {
    const l = options.login;
    const w = options.loaded;
    const mismatches: string[] = [];
    if (w.bundleId !== l.bundleId || w.bundleBuild !== l.bundleBuild) {
      mismatches.push(`bundle ${w.bundleId}/${w.bundleBuild} ≠ shard ${l.bundleId}/${l.bundleBuild}`);
    }

    if (w.catalogueVersion !== l.catalogueVersion) {
      mismatches.push(`catalogue-${w.catalogueVersion} ≠ shard catalogue-${l.catalogueVersion}`);
    }

    if (w.motorParamsHash !== l.motorParamsHash) {
      mismatches.push('MotorParams differ from the shard\'s');
    }

    if (mismatches.length > 0) {
      return Promise.reject(new Error(`refusing to connect, prediction would diverge: ${mismatches.join('; ')}`));
    }

    return new Promise((resolve, reject) => {
      const c = new NetClient(options, resolve, reject);
      c.client.start();
    });
  }

  /**
   * Queues one tick of input (typed, zero allocation) and sends it now. Never throws, since it runs on the tick path: returns the seq (> 0), or
   * {@link SEND_NOT_CONNECTED} while no session is open (between a drop and the resume, or after close), {@link SEND_SESSION_PENDING} between a
   * later session's WELCOME and its onSession, or another negative code if the queue
   * refused it (the SDK's CommandRefused).
   */
  sendMove(input: MoveInput): number {
    const q = this.queue;
    const conn = this.connection;
    if (q === null || conn === null) {
      return SEND_NOT_CONNECTED;
    }

    // A later session is open but its first SELF (onSession) has not arrived: inputs sent now would carry the new session's seqs while the
    // client still predicts on the old history. Refuse until the client has rebound.
    if (this.sessionPending) {
      return SEND_SESSION_PENDING;
    }

    const m = this.move;
    m.Forward = input.forward;
    m.Strafe = input.strafe;
    m.Buttons = input.buttons;
    m.Fx = input.fx;
    m.Fz = input.fz;
    try {
      const seq = q.enqueueTyped(commands.MoveCmd, m, this.applier?.realmFrame ?? null);
      q.flush(this.lastTick(), (bytes) => conn.send(bytes), this.applier?.realmFrame ?? null);
      return seq;
    } catch {
      // The socket closed between the check and the send (the SDK throws "the connection is not open"): the same answer as the check's.
      return SEND_NOT_CONNECTED;
    }
  }

  close(): void {
    this.ping?.stop();
    this.client.stop();
    if (this.options.reconnect === 'resume') {
      // The SDK reports a stop as a close without retrying, so with 'resume' onGiveUp never sees it: say it here.
      this.options.onClosed?.(1000, 'closed');
    }
  }

  /** Smoothed round-trip time from PING/PONG, in ms (0 until the first pong). */
  get rttMs(): number {
    return this.ping?.rttMs ?? 0;
  }

  private lastTick(): number {
    const t = this.applier?.world.tick ?? -1;
    return t < 0 ? 0 : t;
  }

  private onWelcome(session: SessionInfo, connection: Connection): void {
    this.connection = connection;
    const plan = session.plan;
    this.applier = new FrameApplier(plan, { clock: this.clock, decoders, catalogHash: session.catalogHash });
    this.queue = new CommandQueue({ plan, commands, catalogHash: session.catalogHash });
    this.ownerIndex = {};
    const archetype = plan.archetypes.find((a) => a.name === 'Player');
    for (const f of archetype?.ownerFields ?? []) {
      this.ownerIndex[f.name] = f.index;
    }

    this.remotes = new Remotes(this.applier.world.archetypes[0]!, this.options.heightAt);
    this.ping?.stop();
    this.ping = new PingScheduler({
      pingHz: plan.catalog.tick.pingHz,
      send: (message) => connection.sendPing(message),
      lastAppliedTick: () => this.lastTick(),
    });
    this.ping.start();
  }

  private onTick(message: Uint8Array, recvMs: number): void {
    const applier = this.applier;
    if (applier === null) {
      return;
    }

    this.bytesIn += message.byteLength;
    this.messagesIn++;
    applier.apply(message, recvMs);
    const self = applier.selfState;
    if (self.version !== this.selfVersion) {
      this.selfVersion = self.version;
      this.readSelf();
      if (this.remotes !== null) {
        this.remotes.heroNetId = self.netId;
      }
    }

    if (this.remotes !== null) {
      this.options.onFrame?.(this.remotes);
    }
  }

  private readSelf(): void {
    const self = this.applier!.selfState;
    const h = this.hero;
    h.lastSeq = self.lastSeq;
    h.serverTick = this.lastTick();
    const n = self.numbers;
    const i = this.ownerIndex;
    const read = (name: string, fallback: number): number => {
      const k = i[name];
      return k === undefined || self.present[k] !== 1 ? fallback : n[k]![0]!;
    };
    h.x = read('X', h.x);
    h.y = read('Y', h.y);
    h.z = read('Z', h.z);
    h.vx = read('Vx', h.vx);
    h.vy = read('Vy', h.vy);
    h.vz = read('Vz', h.vz);
    h.fx = read('Fx', h.fx);
    h.fz = read('Fz', h.fz);
    h.mode = read('Mode', h.mode);
    h.flags = read('Flags', h.flags);
    h.queueDepth = read('QueueDepth', h.queueDepth);
    h.repeats = read('Repeats', h.repeats);
    h.ackSeq = read('AckSeq', h.ackSeq);
    h.hasState ||= self.received && self.archetype !== null;
    if (self.archetype !== null && self.netId !== 0) {
      if (this.sessionPending) {
        // Same entity = resumed (a netId names one entity for its whole life); a different one = a fresh body.
        this.sessionPending = false;
        this.options.onSession?.(self.netId === this.heroNetId ? 'resumed' : 'new', h);
      }

      this.heroNetId = self.netId;
    }

    this.options.onSelf?.(h);
  }
}
