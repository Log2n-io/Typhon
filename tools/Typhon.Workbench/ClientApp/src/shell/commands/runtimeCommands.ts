import {
  postApiSessionsSessionIdRuntimePause,
  postApiSessionsSessionIdRuntimeResume,
  postApiSessionsSessionIdRuntimeScale,
  postApiSessionsSessionIdRuntimeStep,
} from '@/api/generated/runtime/runtime';
import type { RuntimeCommandResultDto } from '@/api/generated/model';
import { FetchError } from '@/api/client';
import { logError, logInfo, logWarn } from '@/stores/useLogStore';
import { useSessionStore } from '@/stores/useSessionStore';
import { DEFAULT_MAX_TIME_SCALE, isSpeedInRange, useRuntimeControlStore } from '@/stores/useRuntimeControlStore';
import type { CommandItem } from './baseCommands';

/**
 * Runtime control commands (ADR-078, design Runtime/17 §7.5): pause, resume, step and scale the live engine the session watches.
 *
 * Fire-and-forget on purpose. Each command's effect is shown when the engine echoes it over the runtime SSE stream, which every tab hears —
 * nothing here writes the engine's state, so the transport can never display a state the engine did not report. What it does record is a command
 * that did NOT plainly succeed (`useRuntimeControlStore.outcome`): no answer within the server's wait reads as "no answer", never as done, and a
 * failure to reach the engine as a failure. A refusal arrives with the engine's echo (`refused` + `reason`), for every tab.
 */

/** The speeds the transport and the palette offer. `unpaced` is the engine's `TimeScale = +∞`; scale 0 is refused by design (use Pause). */
export const RUNTIME_SPEEDS: ReadonlyArray<number | 'unpaced'> = [0.1, 0.25, 0.5, 1, 2, 4, 10, 'unpaced'];

async function run(
  label: string,
  send: (sessionId: string) => Promise<{ data?: RuntimeCommandResultDto } | unknown>,
): Promise<void> {
  const sessionId = useSessionStore.getState().sessionId;
  if (!sessionId) return;
  const { setOutcome } = useRuntimeControlStore.getState();
  try {
    const response = (await send(sessionId)) as { data?: RuntimeCommandResultDto } | undefined;
    if (response?.data && response.data.acknowledged === false) {
      // The server waited and heard nothing: the command may or may not run. Say so — never log it as done.
      const message = `${label}: no answer from the engine yet — its state is unknown until it reports one`;
      logWarn(message, { sessionId });
      setOutcome({ kind: 'timeout', message, seq: Number(response.data.seq) });
      return;
    }
    logInfo(label, { sessionId });
    setOutcome(null);
  } catch (err) {
    const message = (err as Error)?.message ?? String(err);
    if (err instanceof FetchError && err.problem.title === 'command_refused') {
      // The engine refused it; its echo (refused + reason) shows that in every tab.
      logWarn(`${label} refused: ${message}`, { sessionId });
      setOutcome(null);
      return;
    }
    logError(`${label} failed`, { sessionId, error: message });
    setOutcome({ kind: 'failed', message: `${label} failed: ${message}` });
  }
}

/** The speeds the engine in front of us accepts: {@link RUNTIME_SPEEDS} within its advertised `MaxTimeScale`. */
export function availableSpeeds(maxTimeScale: number = DEFAULT_MAX_TIME_SCALE): Array<number | 'unpaced'> {
  return RUNTIME_SPEEDS.filter((s) => isSpeedInRange(s, maxTimeScale));
}

export const pauseEngine = (): Promise<void> => run('Pause engine', (id) => postApiSessionsSessionIdRuntimePause(id));

export const resumeEngine = (): Promise<void> =>
  run('Resume engine', (id) => postApiSessionsSessionIdRuntimeResume(id));

export const stepEngine = (count = 1): Promise<void> =>
  run(`Step ${count} tick${count === 1 ? '' : 's'}`, (id) => postApiSessionsSessionIdRuntimeStep(id, { count }));

export const setEngineSpeed = (speed: number | 'unpaced'): Promise<void> =>
  run(speed === 'unpaced' ? 'Speed unpaced' : `Speed ×${speed}`, (id) =>
    postApiSessionsSessionIdRuntimeScale(
      id,
      speed === 'unpaced' ? { unpaced: true } : { scale: speed, unpaced: false },
    ),
  );

/** Palette entries. Only built while the session has the `control` capability (see `buildBaseCommands`). */
export function buildRuntimePaletteCommands(): CommandItem[] {
  return [
    {
      id: 'runtime-pause',
      label: 'Pause engine',
      keywords: 'pause hold freeze tick control runtime engine',
      action: () => void pauseEngine(),
    },
    {
      id: 'runtime-resume',
      label: 'Resume engine',
      keywords: 'resume run play continue tick control runtime engine',
      action: () => void resumeEngine(),
    },
    {
      id: 'runtime-step-1',
      label: 'Step 1',
      keywords: 'step one tick advance single tick control runtime',
      action: () => void stepEngine(1),
    },
    {
      id: 'runtime-step-10',
      label: 'Step 10',
      keywords: 'step ten ticks advance tick control runtime',
      action: () => void stepEngine(10),
    },
    ...availableSpeeds(useRuntimeControlStore.getState().state?.maxTimeScale).map<CommandItem>((speed) => ({
      id: `runtime-speed-${speed}`,
      label: speed === 'unpaced' ? 'Speed unpaced' : `Speed ×${speed}`,
      keywords: 'speed time scale slow motion fast forward unpaced tick control runtime',
      action: () => void setEngineSpeed(speed),
    })),
  ];
}
