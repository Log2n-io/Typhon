import { create } from 'zustand';
import type { ControlStateDto } from '@/api/generated/model';

/** The engine's run state, with the wire values pinned by ADR-078 / design Runtime/17 §4.1. */
export type RunState = 'NotStarted' | 'Running' | 'Paused' | 'Stepping' | 'Stopped' | 'Faulted';

/**
 * The live engine's control state (ADR-078), exactly as the engine last echoed it. Mirrors the server's `ControlStateDto` with its
 * numbers normalised (the generated type allows numeric strings for 64-bit fields).
 */
export interface ControlState {
  runState: RunState;
  /** The engine accepts control on this connection. */
  allowed: boolean;
  /** This Workbench's token was accepted: its commands are executed. */
  controller: boolean;
  /** Stopped or faulted: no command can change the state. */
  terminal: boolean;
  tickNumber: number;
  /** Requested time scale; 0 when unpaced. */
  scale: number;
  unpaced: boolean;
  achievedScale: number;
  stepsPending: number;
  leaseMs: number;
  ackSeq: number;
  reason: string;
  /** The command `ackSeq` answers was refused by the engine; `reason` says why. */
  refused: boolean;
  /** The engine is held by this Workbench's own, unchanged hold — the one its lease releases. False for an application's pause. */
  remoteHold: boolean;
  /** Control is allowed but the engine answered this Workbench's hello Refused: the control token is wrong, the session is read-only. */
  tokenRefused: boolean;
  /** The engine's `RuntimeOptions.MaxTimeScale`: it accepts a time scale in [1/max, max], or unpaced. */
  maxTimeScale: number;
  /** Control is off by configuration — the opt-in default: shown as a plain live attach, never as "control unavailable". */
  controlOff: boolean;
  /** Why the engine refused this Workbench's hello when it was not the token (an unknown version); empty otherwise. */
  helloRefusal: string;
}

/**
 * What became of this tab's last command when the engine did not simply execute it: no answer within the server's wait (`timeout` — the state is
 * unknown until the engine echoes one), or a failure to reach it (`failed`). A refusal is not recorded here: the engine's echo carries it
 * (`refused` + `reason`) to every tab.
 */
export interface CommandOutcome {
  kind: 'timeout' | 'failed';
  message: string;
  /** For a timeout, the command's sequence number: the outcome clears once an echo's `ackSeq` reaches it — the engine did answer, late. */
  seq?: number;
}

/** The engine's default `RuntimeOptions.MaxTimeScale`, for a state that does not carry one. */
export const DEFAULT_MAX_TIME_SCALE = 64;

/** Normalises a server DTO (from SSE or a command response). Null/undefined in, null out. */
export function toControlState(dto: ControlStateDto | null | undefined): ControlState | null {
  if (!dto) return null;
  return {
    runState: (dto.runState ?? 'NotStarted') as RunState,
    allowed: dto.allowed,
    controller: dto.controller,
    terminal: dto.terminal,
    tickNumber: Number(dto.tickNumber),
    scale: Number(dto.scale),
    unpaced: dto.unpaced,
    achievedScale: Number(dto.achievedScale),
    stepsPending: Number(dto.stepsPending),
    leaseMs: Number(dto.leaseMs),
    ackSeq: Number(dto.ackSeq),
    reason: dto.reason ?? '',
    refused: dto.refused ?? false,
    remoteHold: dto.remoteHold ?? false,
    tokenRefused: dto.tokenRefused ?? false,
    maxTimeScale: Number(dto.maxTimeScale ?? 0) > 0 ? Number(dto.maxTimeScale) : DEFAULT_MAX_TIME_SCALE,
    controlOff: dto.controlOff ?? false,
    helloRefusal: dto.helloRefusal ?? '',
  };
}

interface RuntimeControlStoreState {
  /**
   * The engine's last echoed state; null when unknown (no live engine, not connected, or an engine that predates control). The UI renders only
   * this — never a state it expects a click to produce.
   */
  state: ControlState | null;
  /**
   * Applies an echoed state from the SSE stream — the only writer. Command responses are deliberately not applied: they carry the same echo,
   * and a single ordered source cannot roll the display back the way two racing ones could. Null means the engine is gone.
   */
  apply: (next: ControlState | null) => void;
  /** This tab's last command outcome when it was not a plain success; null after one that was. Written by `runtimeCommands` only. */
  outcome: CommandOutcome | null;
  setOutcome: (outcome: CommandOutcome | null) => void;
  reset: () => void;
}

export const useRuntimeControlStore = create<RuntimeControlStoreState>((set) => ({
  state: null,
  outcome: null,
  // A late echo answers a timed-out command: once its ackSeq reaches the command's seq, "no answer" is no longer true. Gone engine: nothing to wait for.
  apply: (next) =>
    set((s) => ({
      state: next,
      outcome:
        s.outcome?.kind === 'timeout' &&
        (next === null || (s.outcome.seq !== undefined && next.ackSeq >= s.outcome.seq))
          ? null
          : s.outcome,
    })),
  setOutcome: (outcome) => set({ outcome }),
  reset: () => set({ state: null, outcome: null }),
}));

/** True while the engine is held (paused or finishing a step budget). */
export const isHeld = (state: ControlState | null): boolean =>
  state !== null && (state.runState === 'Paused' || state.runState === 'Stepping');

/** Whether `speed` is inside the engine's accepted range [1/max, max] (unpaced always is). */
export const isSpeedInRange = (speed: number | 'unpaced', maxTimeScale: number): boolean =>
  speed === 'unpaced' || (speed >= 1 / maxTimeScale && speed <= maxTimeScale);

/** The speed label the transport shows: `×0.25`, `×1`, `unpaced`. */
export function formatScale(state: Pick<ControlState, 'scale' | 'unpaced'>): string {
  if (state.unpaced) return 'unpaced';
  const s = state.scale;
  return `×${Number.isInteger(s) ? s : s.toFixed(s < 1 ? 2 : 1)}`;
}
