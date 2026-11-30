import {
  postApiSessionsSessionIdRuntimePause,
  postApiSessionsSessionIdRuntimeResume,
  postApiSessionsSessionIdRuntimeScale,
  postApiSessionsSessionIdRuntimeStep,
} from '@/api/generated/runtime/runtime';
import { logError, logInfo } from '@/stores/useLogStore';
import { useSessionStore } from '@/stores/useSessionStore';
import type { CommandItem } from './baseCommands';

/**
 * Runtime control commands (ADR-078, design Runtime/17 §7.5): pause, resume, step and scale the live engine the session watches.
 *
 * Fire-and-forget on purpose. Each command's effect is shown when the engine echoes it over the runtime SSE stream, which every tab hears —
 * nothing here writes UI state, so the transport can never display a state the engine did not report.
 */

/** The speeds the transport and the palette offer. `unpaced` is the engine's `TimeScale = +∞`; scale 0 is refused by design (use Pause). */
export const RUNTIME_SPEEDS: ReadonlyArray<number | 'unpaced'> = [0.1, 0.25, 0.5, 1, 2, 4, 10, 'unpaced'];

async function run(label: string, send: (sessionId: string) => Promise<unknown>): Promise<void> {
  const sessionId = useSessionStore.getState().sessionId;
  if (!sessionId) return;
  try {
    await send(sessionId);
    logInfo(label, { sessionId });
  } catch (err) {
    logError(`${label} failed`, { sessionId, error: (err as Error)?.message ?? String(err) });
  }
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
    ...RUNTIME_SPEEDS.map<CommandItem>((speed) => ({
      id: `runtime-speed-${speed}`,
      label: speed === 'unpaced' ? 'Speed unpaced' : `Speed ×${speed}`,
      keywords: 'speed time scale slow motion fast forward unpaced tick control runtime',
      action: () => void setEngineSpeed(speed),
    })),
  ];
}
