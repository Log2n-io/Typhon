import { useState, type ReactNode } from 'react';
import { Ban, Pause, Play, StepForward, TriangleAlert } from 'lucide-react';
import { useSessionCapability } from '@/stores/useSessionStore';
import {
  formatScale,
  isHeld,
  useRuntimeControlStore,
  type ControlState,
  type RunState,
} from '@/stores/useRuntimeControlStore';
import {
  availableSpeeds,
  pauseEngine,
  resumeEngine,
  setEngineSpeed,
  stepEngine,
} from '@/shell/commands/runtimeCommands';

/** Why the transport is absent although the engine allows control: it answered the hello Refused. */
export const TOKEN_REFUSED_HINT =
  'The engine allows runtime control but refused this session’s control token, so the session is read-only. Re-attach with the engine’s ' +
  'Typhon:Profiler:ControlToken (through a tunnel the local token file is not the engine’s).';

/** The warning ADR-078 / design §7.4 asks the UI to state: a remote hold is leased, and the lease ends with the connection. */
export const DISCONNECT_RESUMES_WARNING =
  'Disconnect resumes the engine: a hold made from the Workbench is leased, and it is released when this session disconnects or every tab closes.';

const STATE_TONE: Record<RunState, string> = {
  NotStarted: 'text-muted-foreground',
  Running: 'text-green-600 dark:text-green-400',
  Paused: 'text-amber-600 dark:text-amber-400',
  Stepping: 'text-sky-600 dark:text-sky-400',
  Stopped: 'text-muted-foreground',
  Faulted: 'text-destructive',
};

interface Props {
  /** The profiler-header mirror: no tick readout, no warning text (the icon carries it). */
  compact?: boolean;
}

/**
 * Runtime transport (ADR-078, design Runtime/17 §7.5): pause / resume, step, speed — for a session that can control its live engine.
 *
 * <p><b>Renders only what the engine echoed.</b> Every value shown comes from {@link useRuntimeControlStore}, fed by the runtime SSE stream; a click
 * sends a command and changes nothing locally. The Pause/Resume button therefore flips when the engine says it is held, not when the user clicks.</p>
 *
 * <p>Without the `control` capability (AC 3.8) there are no buttons — never dead ones. What shows instead says why: "token refused" when the
 * engine allows control but refused this session's token (the operator can fix that one, typically the wrong token through a tunnel), "control
 * unavailable" with the engine's reason when it does not allow control, nothing for an engine that predates control (no state at all).</p>
 *
 * <p>Command outcomes the engine did not simply execute are shown too: a refusal, from the engine's echo (every tab), and this tab's command that got
 * no answer in time or could not be sent — never read as success.</p>
 */
export default function RuntimeTransport({ compact = false }: Props) {
  const hasControl = useSessionCapability('control');
  const state = useRuntimeControlStore((s) => s.state);
  const outcome = useRuntimeControlStore((s) => s.outcome);
  const [busy, setBusy] = useState(false);

  const prefix = compact ? 'profiler-runtime' : 'runtime';
  if (!hasControl && state?.tokenRefused) {
    return (
      <span
        className="flex items-center gap-1 text-destructive"
        title={TOKEN_REFUSED_HINT}
        data-testid={`${prefix}-token-refused`}
      >
        <TriangleAlert className="h-3.5 w-3.5" aria-hidden="true" />
        {!compact && <span className="text-fs-xs">token refused</span>}
      </span>
    );
  }
  // "control unavailable": an engine that tried to allow control and could not (a malformed token, a second runtime…), or refused this hello for a
  // reason other than the token (an unknown version). Never for the opt-in default (controlOff): that is a plain live attach (review 4).
  const unavailableReason =
    state === null ? '' : state.helloRefusal || (!state.allowed && !state.controlOff ? state.reason : '');
  if (!hasControl && state !== null && unavailableReason) {
    return (
      <span
        className="flex max-w-[28rem] items-center gap-1 text-muted-foreground"
        title={unavailableReason}
        data-testid={`${prefix}-control-unavailable`}
      >
        <Ban className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
        {!compact && <span className="truncate text-fs-xs">control unavailable: {unavailableReason}</span>}
      </span>
    );
  }
  if (!hasControl || state === null) {
    return null;
  }
  const speeds = availableSpeeds(state.maxTimeScale);

  const held = isHeld(state);
  const disabled = busy || state.terminal;

  const send = async (action: () => Promise<void>) => {
    setBusy(true);
    try {
      await action();
    } finally {
      setBusy(false);
    }
  };

  return (
    <span className="flex items-center gap-1" data-testid={`${prefix}-transport`}>
      <span
        className={`font-medium ${STATE_TONE[state.runState] ?? 'text-muted-foreground'}`}
        title={stateTitle(state)}
        data-testid={`${prefix}-state`}
      >
        {state.runState}
      </span>

      {held ? (
        <TransportButton
          label="Resume engine"
          testId={`${prefix}-resume`}
          disabled={disabled}
          onClick={() => void send(resumeEngine)}
        >
          <Play className="h-3.5 w-3.5" />
        </TransportButton>
      ) : (
        <TransportButton
          label="Pause engine"
          testId={`${prefix}-pause`}
          disabled={disabled}
          onClick={() => void send(pauseEngine)}
        >
          <Pause className="h-3.5 w-3.5" />
        </TransportButton>
      )}
      <TransportButton
        label="Step 1 tick"
        testId={`${prefix}-step`}
        disabled={disabled}
        onClick={() => void send(() => stepEngine(1))}
      >
        <StepForward className="h-3.5 w-3.5" />
      </TransportButton>

      <select
        aria-label="Engine speed"
        title={`Requested ${formatScale(state)}; achieved ×${state.achievedScale.toFixed(2)}`}
        value={state.unpaced ? 'unpaced' : String(state.scale)}
        disabled={disabled}
        onChange={(e) => {
          const v = e.target.value;
          void send(() => setEngineSpeed(v === 'unpaced' ? 'unpaced' : Number(v)));
        }}
        className="h-5 rounded border border-border bg-card px-1 text-fs-xs text-foreground disabled:opacity-50"
        data-testid={`${prefix}-speed`}
      >
        {/* The echoed scale may be one the menu does not list (set by the application): show it rather than lie with the nearest entry. */}
        {!state.unpaced && !speeds.includes(state.scale) && (
          <option value={String(state.scale)}>{formatScale(state)}</option>
        )}
        {speeds.map((s) => (
          <option key={String(s)} value={String(s)}>
            {s === 'unpaced' ? 'unpaced' : `×${s}`}
          </option>
        ))}
      </select>

      {!compact && (
        <span
          className="font-mono tabular-nums"
          title="Engine tick, as the engine last reported it"
          data-testid={`${prefix}-tick`}
        >
          #{state.tickNumber.toLocaleString()}
        </span>
      )}

      {state.remoteHold && (
        <span
          className="flex items-center gap-1 text-amber-600 dark:text-amber-400"
          title={DISCONNECT_RESUMES_WARNING}
          data-testid={`${prefix}-lease-warning`}
        >
          <TriangleAlert className="h-3.5 w-3.5" aria-hidden="true" />
          {!compact && <span className="text-fs-xs">disconnect resumes</span>}
        </span>
      )}

      {state.refused && state.reason && (
        <span
          className="flex max-w-[24rem] items-center gap-1 text-destructive"
          title={state.reason}
          data-testid={`${prefix}-refused`}
        >
          <Ban className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
          {!compact && <span className="truncate text-fs-xs">refused: {state.reason}</span>}
        </span>
      )}

      {outcome && (
        <span
          className={`flex max-w-[24rem] items-center gap-1 ${outcome.kind === 'failed' ? 'text-destructive' : 'text-amber-600 dark:text-amber-400'}`}
          title={outcome.message}
          data-testid={`${prefix}-outcome-${outcome.kind}`}
        >
          <TriangleAlert className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
          {!compact && (
            <span className="truncate text-fs-xs">{outcome.kind === 'timeout' ? 'no answer' : 'command failed'}</span>
          )}
        </span>
      )}
    </span>
  );
}

function TransportButton({
  label,
  testId,
  disabled,
  onClick,
  children,
}: {
  label: string;
  testId: string;
  disabled: boolean;
  onClick: () => void;
  children: ReactNode;
}) {
  return (
    <button
      type="button"
      aria-label={label}
      title={label}
      disabled={disabled}
      onClick={onClick}
      className="flex h-5 w-5 shrink-0 items-center justify-center rounded text-foreground hover:bg-muted/60 disabled:opacity-40"
      data-testid={testId}
    >
      {children}
    </button>
  );
}

function stateTitle(state: ControlState): string {
  if (state.terminal) return `The engine is ${state.runState.toLowerCase()}: no command can change it.`;
  if (state.stepsPending > 0) return `${state.stepsPending} step(s) pending`;
  return `Engine ${state.runState.toLowerCase()} at ${formatScale(state)}`;
}
