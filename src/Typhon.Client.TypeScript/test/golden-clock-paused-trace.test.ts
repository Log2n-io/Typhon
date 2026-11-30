import { describe, expect, it } from 'vitest';
import { Clock } from '../src/index.js';
import { bits, fromBits, goldenJson } from './golden-support.js';

/*
 * clock-paused-trace: the cross-language pin of the clock under tick control (17-tick-control § 6.5 f, AC 2.6). The
 * .NET SDK generated it by driving its Clock through a held, stepped, resumed and slowed stream in a FrameApplier's call
 * order; this side replays the same events and must report the same bits after every step.
 */

interface UpdateExpect {
  readonly renderTick: number;
  readonly renderFrac: string;
  readonly offsetMs: string;
  readonly renderDelayMs: string;
  readonly tickPeriodMs: string;
  readonly latestTick: number;
  readonly isPaused: boolean;
  readonly timeScale: string;
}

type ClockEvent =
  | { readonly op: 'frame'; readonly tick: number; readonly recvMs: string }
  | { readonly op: 'period'; readonly tick: number; readonly periodMs: string }
  | { readonly op: 'pause' }
  | { readonly op: 'resume' }
  | { readonly op: 'update'; readonly nowMs: string; readonly expect: UpdateExpect };

interface ClockPausedTraceVector {
  readonly options: { readonly tickPeriodMs: string };
  readonly events: ClockEvent[];
}

const vector = goldenJson('clock-paused-trace') as ClockPausedTraceVector;

describe('golden clock-paused-trace', () => {
  it('replays every event to the same clock', () => {
    const clock = new Clock({ tickPeriodMs: fromBits(vector.options.tickPeriodMs) });
    let updates = 0;
    let pausedUpdates = 0;
    vector.events.forEach((e, i) => {
      const at = `event ${i} (${e.op})`;
      switch (e.op) {
        case 'frame':
          clock.onFrame(e.tick, fromBits(e.recvMs));
          break;
        case 'period':
          clock.onPeriodChange(e.tick, fromBits(e.periodMs));
          break;
        case 'pause':
          clock.onPause();
          break;
        case 'resume':
          clock.onResume();
          break;
        case 'update': {
          clock.update(fromBits(e.nowMs));
          updates++;
          pausedUpdates += clock.isPaused ? 1 : 0;
          expect(
            {
              renderTick: clock.renderTick,
              renderFrac: bits(clock.renderFrac),
              offsetMs: bits(clock.offsetMs),
              renderDelayMs: bits(clock.renderDelayMs),
              tickPeriodMs: bits(clock.tickPeriodMs),
              latestTick: clock.latestTick,
              isPaused: clock.isPaused,
              timeScale: bits(clock.timeScale),
            },
            at,
          ).toEqual(e.expect);
          break;
        }
      }
    });

    expect(updates).toBeGreaterThan(500);
    expect(pausedUpdates).toBeGreaterThan(100);
  });
});
