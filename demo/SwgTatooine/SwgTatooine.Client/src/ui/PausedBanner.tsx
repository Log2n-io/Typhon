import { useStats } from '../state/stats-store';
import { useUi } from '../state/ui-store';

/** The speeds an operator is offered, as the server's `TickControl` accepts them (1/16 to 16). */
export const TIME_SCALES: readonly number[] = [0.25, 0.5, 1, 2, 4];

/** A scale as a person reads it: ×¼, ×½, ×1, ×2. */
export function scaleLabel(scale: number): string {
  if (Math.abs(scale - 0.25) < 0.01) {
    return '×¼';
  }

  if (Math.abs(scale - 0.5) < 0.01) {
    return '×½';
  }

  return `×${scale >= 10 ? scale.toFixed(0) : scale.toFixed(scale % 1 === 0 ? 0 : 2)}`;
}

/**
 * The world's clock, said out loud (#1710): a banner while the world is held or running at another speed, for every viewer, whoever held it.
 *
 * <b>Not a modal.</b> A pause exists to look at the world — click a creature, orbit, read a panel, step — so nothing here blocks the screen; what a
 * held world cannot do (move, fight, trade) is greyed and refused instead (`.world-paused` in `App`, the source's gates). An operator gets the
 * controls in the banner itself: resume, step one or ten ticks, and the speed.
 */
export function PausedBanner() {
  const paused = useUi((s) => s.paused);
  const timeScale = useUi((s) => s.timeScale);
  const requestTime = useUi((s) => s.requestTime);
  const canPause = useStats((s) => s.stats?.canPause) ?? false;
  const canStep = useStats((s) => s.stats?.canStep) ?? false;
  const scaled = Math.abs(timeScale - 1) > 0.01;
  if (!paused && !scaled) {
    return null;
  }

  return (
    <div className="panel paused-banner" role="status" aria-live="polite">
      <span className="paused-banner-title">
        {paused ? 'Simulation paused' : `Slow motion ${scaleLabel(timeScale)}`}
      </span>
      {paused && !canPause ? (
        <span className="hint">the world is held by an operator — actions are disabled</span>
      ) : null}
      {canPause ? (
        <span className="paused-banner-controls time-control">
          {paused ? (
            <button
              type="button"
              onClick={() => {
                requestTime('resume');
              }}
            >
              Resume
            </button>
          ) : (
            <button
              type="button"
              onClick={() => {
                requestTime('pause');
              }}
            >
              Pause
            </button>
          )}
          {paused && canStep ? (
            <>
              <button
                type="button"
                title="Run one tick, then hold again"
                onClick={() => {
                  requestTime('step', 1);
                }}
              >
                Step
              </button>
              <button
                type="button"
                title="Run ten ticks, then hold again"
                onClick={() => {
                  requestTime('step', 10);
                }}
              >
                Step 10
              </button>
            </>
          ) : null}
          {canStep ? <SpeedPicker scale={timeScale} /> : null}
        </span>
      ) : null}
    </div>
  );
}

/** The speed buttons, the observed scale lit. */
export function SpeedPicker({ scale }: { readonly scale: number }) {
  const requestTime = useUi((s) => s.requestTime);
  return (
    <span className="speed-picker time-control" title="How fast the world runs, for every connected client">
      {TIME_SCALES.map((s) => (
        <button
          key={s}
          type="button"
          className={Math.abs(scale - s) < 0.01 ? 'active' : ''}
          onClick={() => {
            requestTime('scale', s);
          }}
        >
          {scaleLabel(s)}
        </button>
      ))}
    </span>
  );
}
