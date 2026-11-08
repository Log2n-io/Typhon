// The agreed NetClient shape (design §6, mmo-shard 2026-11-07), as CLINT consumes it. The real implementation wraps
// @mmorpg/netwk (Typhon Subscriptions SDK); until it lands, FakeNetClient (fake-net.ts) implements it over the offline
// loopback. Only this file and the adapter know the transport.

import type { MotorParams, MoveInput } from '@mmorpg/motor';
import type { SelfState } from './offline';

export interface LoginInfo {
  entityId: number;
  serverTick: number;
  tickRate: number;
  /** Server authority: the client steps with these (motorParamsHash checked by the client wrapper). */
  motorParams: MotorParams;
  bundleId: string;
  build: string;
  catalogue: number;
}

/** Terrain height at (x, z); NaN when unknown. A grounded remote sample carries no height (#1616): the client supplies it. */
export type HeightAt = (x: number, z: number) => number;

/** One remote's rendered sample at a (fractional) server tick. Reused by the caller. */
export interface RemoteSample {
  x: number;
  y: number;
  z: number;
  /** Velocity in m/s (AVATR's locomotion blend reads it). */
  vx: number;
  vy: number;
  vz: number;
  /** Heading ψ (MOTOR §2: f = (−sin ψ, −cos ψ)). */
  heading: number;
  mode: number;
  mounted: boolean;
}

export interface RemoteInfo {
  readonly id: number;
  /** 0 = player, 1 = bot. */
  readonly kind: number;
  readonly name: string;
  readonly appearanceSeed: number;
}

export interface RemoteSet {
  /** Ids that entered / left interest since the last `ackChanges` (reused arrays). */
  readonly entered: readonly number[];
  readonly left: readonly number[];
  info(id: number): RemoteInfo | undefined;
  /** Evaluates remote `id` at server tick `tick` (past = interpolation). False when unknown or no segment covers it. */
  sample(id: number, tick: number, heightAt: HeightAt, out: RemoteSample): boolean;
  /** Ids currently in interest. */
  ids(): Iterable<number>;
}


export interface NetStats {
  bytesIn: number;
  bytesOut: number;
  segmentsIn: number;
}

/** Called with each remote correction (horizontal jump of a new segment, m) and the remote's id. */
export type CorrectionSink = (id: number, jumpM: number) => void;

export interface NetClient {
  readonly login: LoginInfo;
  /**
   * One MoveCmd per client tick (CommandQueue.enqueueTyped on the real client, #1614), labelled with the predictor's seq it
   * will carry. Returns false when the input was not sent (no open session, refused): the caller then does not predict it,
   * so the predictor and the wire never disagree on which inputs exist. Never throws.
   */
  sendMove(seq: number, input: MoveInput): boolean;
  /** Hero authority (SELF). The state object is reused. */
  onSelf(cb: (m: Readonly<SelfState>) => void): void;
  /** Advances the transport: delivers SELF and remote changes. Called once per client tick. */
  pump(): void;
  readonly remotes: RemoteSet;
  /** The consumer has applied `remotes.entered` / `left`: clear them (they accumulate across ticks and frames until then). */
  ackChanges(): void;
  /** Estimated current server tick (fractional) at `nowMs`. */
  serverTickAt(nowMs: number): number;
  /**
   * Render tick for remotes at `nowMs`: behind the server by a delay large enough that the segment due next is already
   * held (design §4.3). Called once per frame.
   */
  renderTickAt(nowMs: number): number;
  readonly rttMs: number;
  readonly stats: NetStats;
  /** Remote correction observer (HUD tolerance readout). */
  onCorrection: CorrectionSink | null;
  close(): void;
}
