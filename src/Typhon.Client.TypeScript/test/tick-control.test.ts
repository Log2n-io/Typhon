import { describe, expect, it } from 'vitest';
import {
  AckReason,
  CatalogPlan,
  Clock,
  CommandQueue,
  CommandRefused,
  MAX_UNSETTLED_COMMANDS,
  FrameApplier,
  parseCatalog,
  TickFlags,
  TickReader,
  WireWriter,
  writeAcksBlock,
  writeEntitiesBlock,
  writeSelfNoneBlock,
  writeTickHeader,
  type EnterRecord,
} from '../src/index.js';
import { goldenBin, goldenJson, RecordingSink, type LogEntry } from './golden-support.js';
import { KITCHEN } from './frames.js';

/*
 * Tick control on the client (17-tick-control § 6.2, § 6.5 f): the PAUSED clock and the keepalive rule — case for case
 * the .NET SDK's ClockTests and FrameApplierTests over the same arrivals.
 */

const PERIOD = 100;
const sentAt = (tick: number) => 5000 + tick * PERIOD;

interface Arrival {
  readonly tick: number;
  readonly paused: boolean;
  readonly periodMs: number;
  readonly recvMs: number;
  readonly keepalive: boolean;
}

interface PausedRun {
  worstPausedLead: number;
  reachedNewestWhilePaused: boolean;
  worstPausedStepRate: number;
  worstJumpTicks: number;
  longestTickMs: number;
  wentBackwards: boolean;
  finalLagTicks: number;
  finalDelayMs: number;
}

const RUN_PERIOD = 50;
/** One period at the slowest rate the clock slews at (−5 %), plus one rendered frame at 60 Hz. */
const TICK_BOUND_MS = RUN_PERIOD / 0.95 + 1000 / 60;

/**
 * A server stream with a hold, driven through the clock in the order the appliers drive it (pause, period, resume,
 * frame), rendered at 60 Hz: the .NET ClockTests.PausedRun.
 */
function pausedRun(holdMs: number, steps: number): PausedRun {
  const pauseTick = 100;
  const arrivals: Arrival[] = [];
  let seed = 1705;
  const jitter = () => {
    seed = (seed * 1103515245 + 12345) % 2147483648;
    return 20 + (seed / 2147483648) * 20;
  };
  let last = 0;
  const arrive = (tick: number, paused: boolean, periodMs: number, sentMs: number, keepalive = false) => {
    last = Math.max(last, sentMs + jitter());
    arrivals.push({ tick, paused, periodMs, recvMs: last, keepalive });
  };

  for (let t = 0; t <= pauseTick; t++) {
    arrive(t, false, 0, t * RUN_PERIOD);
  }

  const pauseAt = pauseTick * RUN_PERIOD;
  arrive(pauseTick, true, 0, pauseAt + 1, true);
  let tick = pauseTick;
  let previousStart = pauseAt;
  for (let i = 0; i < steps; i++) {
    const start = pauseAt + holdMs / 2 + i;
    arrive(++tick, true, start - previousStart, start);
    previousStart = start;
  }

  const resumeAt = pauseAt + RUN_PERIOD + holdMs;
  arrive(++tick, false, resumeAt - previousStart, resumeAt);
  arrive(++tick, false, RUN_PERIOD, resumeAt + RUN_PERIOD);
  for (let t = tick + 1; t < tick + 200; t++) {
    arrive(t, false, 0, resumeAt + (t - tick + 1) * RUN_PERIOD);
  }

  const run: PausedRun = {
    worstPausedLead: -Infinity,
    reachedNewestWhilePaused: false,
    worstPausedStepRate: 0,
    worstJumpTicks: 0,
    longestTickMs: 0,
    wentBackwards: false,
    finalLagTicks: 0,
    finalDelayMs: 0,
  };
  const clock = new Clock({ tickPeriodMs: RUN_PERIOD });
  let next = 0;
  let previous = NaN;
  let previousNow = 0;
  let tickEnteredAt = NaN;
  let renderedTick = 0;
  let resumed = false;
  for (let now = 0; now < last; now += 1000 / 60) {
    while (next < arrivals.length && arrivals[next]!.recvMs <= now) {
      const a = arrivals[next++]!;
      if (a.paused) {
        clock.onPause();
      }

      if (!a.keepalive) {
        if (a.periodMs !== 0) {
          clock.onPeriodChange(a.tick - 1, a.periodMs);
        }

        if (!a.paused) {
          resumed ||= clock.isPaused;
          clock.onResume();
        }

        clock.onFrame(a.tick, a.recvMs);
      }
    }

    clock.update(now);
    const render = clock.renderTime;
    if (clock.isPaused) {
      run.worstPausedLead = Math.max(run.worstPausedLead, render - clock.latestTick);
      run.reachedNewestWhilePaused ||= render === clock.latestTick;
      if (!Number.isNaN(previous) && render > previous) {
        run.worstPausedStepRate = Math.max(
          run.worstPausedStepRate,
          ((render - previous) * RUN_PERIOD) / (now - previousNow),
        );
      }
    } else if (resumed && !Number.isNaN(previous)) {
      run.worstJumpTicks = Math.max(run.worstJumpTicks, render - previous);
      run.wentBackwards ||= render < previous;
      if (Number.isNaN(tickEnteredAt) || Math.floor(render) > renderedTick) {
        tickEnteredAt = Number.isNaN(tickEnteredAt) ? previousNow : now;
        renderedTick = Math.floor(render);
      }

      run.longestTickMs = Math.max(run.longestTickMs, now - tickEnteredAt);
    }

    previous = render;
    previousNow = now;
  }

  run.finalLagTicks = clock.latestTick - clock.renderTime;
  run.finalDelayMs = clock.renderDelayMs;
  return run;
}

describe('Clock under tick control', () => {
  // AC 2.6: under PAUSED render time never passes the newest frame; on resume it neither jumps nor holds by more than a
  // period — a hold shorter than the render delay, one the slew alone would take seconds over, one past the snap, a long one.
  for (const holdMs of [100, 800, 1500, 10_000]) {
    it(`stops at the newest frame while paused and resumes without a jump or a hold (${holdMs} ms)`, () => {
      const run = pausedRun(holdMs, 0);
      expect(run.worstPausedLead).toBeLessThanOrEqual(0);
      expect(run.reachedNewestWhilePaused || holdMs < 300).toBe(true);
      expect(run.worstJumpTicks).toBeLessThan(1);
      expect(run.longestTickMs).toBeLessThanOrEqual(TICK_BOUND_MS);
      expect(run.wentBackwards).toBe(false);
      expect(run.finalLagTicks).toBeGreaterThanOrEqual(1);
      expect(run.finalLagTicks).toBeLessThanOrEqual(run.finalDelayMs / RUN_PERIOD + 1);
    });
  }

  for (const steps of [1, 5, 40]) {
    it(`plays stepped frames up to the newest and stops, or snaps to it (${steps} steps)`, () => {
      const run = pausedRun(2000, steps);
      expect(run.worstPausedLead).toBeLessThanOrEqual(0);
      expect(run.reachedNewestWhilePaused).toBe(true);
      expect(run.worstPausedStepRate <= 1 + 1e-9 || run.worstPausedStepRate >= steps).toBe(true);
      expect(run.worstJumpTicks).toBeLessThan(1);
      expect(run.longestTickMs).toBeLessThanOrEqual(TICK_BOUND_MS);
      expect(run.wentBackwards).toBe(false);
    });
  }

  it('takes no sample and no period while paused, and flushes the window on resume', () => {
    const clock = new Clock({ tickPeriodMs: PERIOD });
    for (let t = 0; t < 10; t++) {
      clock.onFrame(t, sentAt(t) + 40);
    }

    clock.onFrame(10, sentAt(10) + 10);
    clock.onPause();
    const heldDelay = clock.renderDelayMs;
    expect(clock.offsetMs).toBe(5010);
    clock.onPeriodChange(10, 4000);
    clock.onFrame(11, sentAt(10) + 4000);
    expect([clock.offsetMs, clock.renderDelayMs, clock.tickPeriodMs, clock.latestTick]).toEqual([
      5010,
      heldDelay,
      PERIOD,
      11,
    ]);
    clock.onResume();
    clock.onFrame(12, sentAt(10) + 9000);
    expect(clock.isPaused).toBe(false);
    expect(clock.offsetMs).toBe(sentAt(10) + 9000 - 12 * PERIOD);
    expect(clock.renderDelayMs).toBe(heldDelay);
  });

  it('reports the time scale as the nominal over the current period, and forgets a pause on reset', () => {
    const clock = new Clock({ tickPeriodMs: 50 });
    expect(clock.timeScale).toBe(1);
    clock.onFrame(0, 0);
    clock.onPeriodChange(0, 200);
    expect(clock.timeScale).toBe(0.25);
    clock.onPeriodChange(10, 12.5);
    expect(clock.timeScale).toBe(4);
    clock.onPause();
    clock.onPeriodChange(20, 10_000);
    expect([clock.isPaused, clock.timeScale]).toEqual([true, 4]);
    clock.reset();
    expect([clock.isPaused, clock.timeScale]).toEqual([false, 1]);
  });

  it('renders the newest frame at once when it starts paused', () => {
    const clock = new Clock({ tickPeriodMs: PERIOD });
    clock.onPause();
    clock.onPeriodChange(69, 30_000);
    clock.onFrame(70, 1000);
    clock.update(1000);
    expect(clock.renderTime).toBe(70);
    clock.onFrame(71, 1010);
    for (let now = 1016; now < 1300; now += 16) {
      clock.update(now);
    }

    expect(clock.renderTime).toBe(71);
    expect(clock.subTickPhase(1000)).toBeNaN();
  });

  for (const newPeriodMs of [400, 25]) {
    it(`keeps render time's tick across a period change behind it (${newPeriodMs} ms)`, () => {
      const clock = new Clock({ tickPeriodMs: PERIOD, minDelayMs: 150, maxDelayMs: 150, initialDelayMs: 150 });
      for (let t = 0; t < 20; t++) {
        clock.onFrame(t, sentAt(t));
      }

      clock.update(sentAt(19));
      const before = clock.renderTime;
      clock.onPeriodChange(17, newPeriodMs);
      clock.update(sentAt(19));
      expect(before).toBeCloseTo(17.5, 9);
      expect(clock.renderTime).toBeCloseTo(before, 9);
    });
  }
});

const plan = CatalogPlan.compile(parseCatalog(goldenBin('catalog-kitchen-sink')));
const beacon = plan.archetypes.find((a) => a.name === 'Beacon')!;

function header(tick: number, flags: number, periodUs = 0): Uint8Array {
  const w = new WireWriter();
  writeTickHeader(w, tick, flags, periodUs);
  return w.toBytes();
}

function beaconFrame(tick: number, flags: number, enters: number[], periodUs = 0): Uint8Array {
  const w = new WireWriter();
  writeTickHeader(w, tick, flags, periodUs);
  const records: EnterRecord[] = enters.map((netId) => ({
    netId,
    position: [netId % 100, -(netId % 100)],
    values: { channel: 1, strength: 0.5, drift: -2 },
  }));
  writeEntitiesBlock(w, tick, beacon, records, [], [], [], KITCHEN);
  return w.toBytes();
}

describe('FrameApplier keepalives and PAUSED', () => {
  it('applies a header-only TICK that does not advance as a keepalive: no frame, no tick, no anomaly, no arrival', () => {
    const clock = new Clock({ tickPeriodMs: 50 });
    const applier = new FrameApplier(plan, { initialRealm: KITCHEN, clock });
    applier.apply(beaconFrame(1, TickFlags.Reset, [5]), 1000);
    applier.apply(beaconFrame(2, 0, []), 1050);
    const offset = clock.offsetMs;
    applier.apply(header(2, 0), 1600);
    applier.apply(header(1, TickFlags.ViewComplete), 2100);
    applier.apply(header(2, 0, 999_000), 2600);
    expect([
      applier.tick,
      applier.world.frames,
      applier.world.anomalies,
      clock.latestTick,
      clock.offsetMs,
      clock.tickPeriodMs,
    ]).toEqual([2, 2, 0, 2, offset, 50]);
    expect(applier.keepalives).toBe(3);

    // A header-only TICK that advances is an empty frame.
    applier.apply(header(3, 0, 100_000), 2700);
    expect([applier.tick, applier.world.frames, clock.latestTick, clock.tickPeriodMs]).toEqual([3, 3, 3, 100]);
  });

  it('ignores a keepalive before the first frame but keeps its PAUSED; a header-only RESET is a frame', () => {
    const clock = new Clock({ tickPeriodMs: 50 });
    const applier = new FrameApplier(plan, { initialRealm: KITCHEN, clock });
    applier.apply(header(70, TickFlags.Paused), 1000);
    expect([applier.tick, applier.world.frames, applier.world.anomalies, clock.latestTick]).toEqual([-1, 0, 0, -1]);
    expect([applier.paused, clock.isPaused, applier.keepalives]).toEqual([true, true, 1]);
    applier.apply(header(70, TickFlags.Reset | TickFlags.Paused), 1100);
    expect([applier.tick, applier.world.frames, applier.paused, clock.latestTick]).toEqual([70, 1, true, 70]);
  });

  it('holds the clock on a PAUSED keepalive and releases it on the resumed frame, whose held PERIOD is no rate', () => {
    const clock = new Clock({ tickPeriodMs: 50 });
    const applier = new FrameApplier(plan, { initialRealm: KITCHEN, clock });
    for (let t = 1; t <= 10; t++) {
      applier.apply(beaconFrame(t, t === 1 ? TickFlags.Reset : 0, []), 1000 + t * 50);
    }

    applier.apply(header(10, TickFlags.Paused), 1510);
    expect([applier.paused, clock.isPaused, applier.world.frames]).toEqual([true, true, 10]);
    applier.apply(beaconFrame(11, 0, [], 10_050_000), 11_550);
    expect([applier.paused, clock.isPaused, clock.tickPeriodMs, clock.offsetMs]).toEqual([
      false,
      false,
      50,
      11_550 - 10 * 50,
    ]);
    expect(clock.timeScale).toBe(1);
  });

  it('a flag-clear keepalive does not resume', () => {
    const applier = new FrameApplier(plan, { initialRealm: KITCHEN });
    applier.apply(beaconFrame(1, TickFlags.Reset, [5]));
    applier.apply(header(1, TickFlags.Paused));
    applier.apply(header(1, 0));
    expect([applier.paused, applier.keepalives, applier.world.frames]).toEqual([true, 2, 1]);
  });

  it('applies a stepped frame, but takes no clock sample from it', () => {
    const clock = new Clock({ tickPeriodMs: 50 });
    const applier = new FrameApplier(plan, { initialRealm: KITCHEN, clock });
    applier.apply(beaconFrame(1, TickFlags.Reset, [5]), 1000);
    applier.apply(header(1, TickFlags.Paused), 1010);
    const offset = clock.offsetMs;
    applier.apply(beaconFrame(2, TickFlags.Paused, [6], 3_000_000), 4000);
    expect([applier.tick, applier.paused, applier.world.anomalies, applier.world.entityCount]).toEqual([2, true, 0, 2]);
    expect([clock.latestTick, clock.offsetMs, clock.tickPeriodMs]).toEqual([2, offset, 50]);
  });
});

describe('CommandQueue unsettled window', () => {
  const steer = plan.commandByName('Steer')!;
  const values = { boost: 1, stance: 1, heading: 0, note: 'go', speed: 0.5 };

  // A held server's lastSeq is frozen while the client keeps sending, and u16 serial comparison breaks at 2^15
  // outstanding: the queue refuses its 2^14 + 1-th unsettled command locally, spending no seq, until settle() moves.
  it('refuses past 2^14 unsettled commands, across the seq wrap, until SELF.lastSeq settles some', () => {
    const queue = new CommandQueue({ plan, now: () => 0, firstSeq: 60_000 });
    // Fed once (nothing settled yet): the window is on.
    queue.settle(59_999);
    let last = -1;
    for (let i = 0; i < MAX_UNSETTLED_COMMANDS; i++) {
      last = queue.enqueue(steer, values);
      if (i % 1000 === 999) {
        queue.flush(1, () => {}, KITCHEN);
      }
    }

    expect(last).toBe((60_000 + MAX_UNSETTLED_COMMANDS - 1) & 0xffff);
    expect(queue.unsettledCount).toBe(MAX_UNSETTLED_COMMANDS);
    expect(queue.enqueue(steer, values)).toBe(CommandRefused.Unsettled);

    // Ahead of the newest taken, or behind the settled one: ignored.
    queue.settle((last + 10) & 0xffff);
    queue.settle(59_000);
    expect(queue.unsettledCount).toBe(MAX_UNSETTLED_COMMANDS);

    // Across the wrap: 60 000 + 6 000 = seq 464.
    queue.settle((60_000 + 5_999) & 0xffff);
    expect(queue.unsettledCount).toBe(MAX_UNSETTLED_COMMANDS - 6_000);
    expect(queue.enqueue(steer, values)).toBe((last + 1) & 0xffff);
  });

  it('starts an empty window after clear(), a session that ended', () => {
    const queue = new CommandQueue({ plan, now: () => 0 });
    queue.enqueue(steer, values);
    queue.enqueue(steer, values);
    expect(queue.unsettledCount).toBe(2);
    queue.clear();
    expect(queue.unsettledCount).toBe(0);
    expect(queue.nextSeq).toBe(3);
  });
});

describe('ACKS PAUSED run', () => {
  // acks-paused-run: the .NET golden of a hold's refused WhileHeld(Reject) commands acknowledged as one run across the
  // seq wrap, (65530, PAUSED) then (3, PAUSED_THROUGH): the call log equals the reference, and the applier keeps both.
  it('golden acks-paused-run decodes to the reference log and applies as two records', () => {
    const vector = goldenJson('acks-paused-run') as { catalog: string; log: LogEntry[] };
    const runPlan = CatalogPlan.compile(parseCatalog(goldenBin(vector.catalog)));
    const sink = new RecordingSink();
    new TickReader(runPlan).read(goldenBin('acks-paused-run'), sink);
    expect(sink.log).toEqual(vector.log);

    const applier = new FrameApplier(runPlan, { initialRealm: KITCHEN });
    applier.apply(goldenBin('acks-paused-run'));
    const acks = applier.acks;
    expect([acks.count, acks.seq[0], acks.reason[0], acks.seq[1], acks.reason[1]]).toEqual([
      2,
      65_530,
      AckReason.Paused,
      3,
      AckReason.PausedThrough,
    ]);
  });

  // The run beside an ordinary record in one ACKS block, which the golden does not carry: each record stays its own.
  it('reads (first, 6) (last, 7) as two records, in order, beside an ordinary one', () => {
    expect([AckReason.Paused, AckReason.PausedThrough]).toEqual([6, 7]);
    const message = Uint8Array.of(
      0x02,
      0x05,
      0x00,
      0x00,
      0x00,
      0x02, // TICK 5, RESET
      0x07,
      0x0a,
      0x03, // ACKS, 10 bytes, 3 records
      0xfa,
      0xff,
      0x06, // 65 530 PAUSED
      0x03,
      0x00,
      0x07, // 3 PAUSED_THROUGH
      0x05,
      0x00,
      0x01, // 5 RATE_LIMITED
    );
    const applier = new FrameApplier(plan, { initialRealm: KITCHEN });
    applier.apply(message);
    const acks = applier.acks;
    expect(acks.count).toBe(3);
    expect([acks.seq[0], acks.reason[0], acks.seq[1], acks.reason[1], acks.seq[2], acks.reason[2]]).toEqual([
      65_530,
      AckReason.Paused,
      3,
      AckReason.PausedThrough,
      5,
      AckReason.RateLimited,
    ]);
  });
});

describe('review 2', () => {
  const steer = plan.commandByName('Steer')!;
  const values = { boost: 1, stance: 1, heading: 0, note: 'go', speed: 0.5 };

  it('never locks a queue nobody feeds: the window is opt-in by settle()', () => {
    const queue = new CommandQueue({ plan, now: () => 0 });
    let refused = 0;
    for (let i = 0; i < 20_000; i++) {
      refused += queue.enqueue(steer, values) < 0 ? 1 : 0;
      if (i % 1000 === 999) {
        queue.flush(1, () => {}, KITCHEN);
      }
    }

    expect(refused).toBe(0);
    expect(queue.unsettledCount).toBe(20_000);
  });

  it('settles a commandQueue from every frame that carries SELF', () => {
    const queue = new CommandQueue({ plan, now: () => 0 });
    const applier = new FrameApplier(plan, { initialRealm: KITCHEN, commandQueue: queue });
    for (let i = 0; i < 10; i++) {
      queue.enqueue(steer, values);
    }

    const w = new WireWriter();
    writeTickHeader(w, 1, TickFlags.Reset, 0);
    writeSelfNoneBlock(w, 4);
    applier.apply(w.toBytes());
    expect(queue.unsettledCount).toBe(6);
  });

  it('returns false for a keepalive and clears the previous frame’s per-frame lists', () => {
    const applier = new FrameApplier(plan, { initialRealm: KITCHEN });
    expect(applier.apply(beaconFrame(1, TickFlags.Reset, [5, 6]))).toBe(true);
    const w = new WireWriter();
    writeTickHeader(w, 2, 0, 0);
    writeAcksBlock(w, [{ seq: 7, reason: AckReason.Rejected }]);
    writeSelfNoneBlock(w, 9);
    applier.apply(w.toBytes());
    expect([applier.acks.count, applier.selfState.received]).toEqual([1, true]);

    expect(applier.apply(header(2, 0))).toBe(false);
    expect([applier.acks.count, applier.selfState.received, applier.selfState.lastSeq]).toEqual([0, false, 9]);
    expect(applier.world.archetypeStore(beacon.idx).enteredCount).toBe(0);
    expect(applier.world.entityCount).toBe(2);
  });

  it('after beginSession, a header-only TICK before the new RESET is a keepalive whatever its tick', () => {
    const applier = new FrameApplier(plan, { initialRealm: KITCHEN });
    applier.apply(beaconFrame(10, TickFlags.Reset, [5]));
    applier.beginSession();
    expect(applier.apply(header(80, TickFlags.Paused))).toBe(false);
    expect(applier.apply(header(80, TickFlags.Reset))).toBe(true);
    expect(applier.apply(header(81, 0))).toBe(true);
    expect([applier.tick, applier.paused, applier.keepalives]).toEqual([81, false, 1]);
  });

  // AC 2.6 as amended: a pause that finds render time past the newest frame (slow motion x0.1, whose 500 ms period
  // outlasts the 300 ms delay ceiling) holds it where it is.
  it('holds render time where it is when a pause finds it past the newest frame', () => {
    const clock = new Clock({ tickPeriodMs: 50 });
    let now = 0;
    let tick = 100;
    clock.onFrame(tick, 0);
    clock.onPeriodChange(tick, 500);
    let recv = 0;
    for (let i = 0; i < 40; i++) {
      tick++;
      recv += 500;
      while (now < recv) {
        now += 16.67;
        clock.update(now);
      }

      clock.onFrame(tick, recv);
    }

    while (now < recv + 400) {
      now += 16.67;
      clock.update(now);
    }

    const before = clock.renderTime;
    clock.onPause();
    let worstBack = 0;
    let previous = before;
    for (let k = 0; k < 120; k++) {
      now += 16.67;
      clock.update(now);
      worstBack = Math.max(worstBack, previous - clock.renderTime);
      previous = clock.renderTime;
    }

    expect(before).toBeGreaterThan(clock.latestTick);
    expect(worstBack).toBe(0);
    expect(clock.renderTime).toBe(before);
  });

  it('shows a scale changed during a hold on the second frame after resume', () => {
    const clock = new Clock({ tickPeriodMs: 50 });
    const applier = new FrameApplier(plan, { initialRealm: KITCHEN, clock });
    for (let t = 1; t <= 10; t++) {
      applier.apply(beaconFrame(t, t === 1 ? TickFlags.Reset : 0, []), t * 50);
    }

    applier.apply(header(10, TickFlags.Paused), 520);
    applier.apply(beaconFrame(11, 0, [], 3_050_000), 3550);
    expect([clock.isPaused, clock.timeScale]).toEqual([false, 1]);
    applier.apply(beaconFrame(12, 0, [], 200_000), 3750);
    expect(clock.timeScale).toBe(0.25);
  });

  it('maps from a PERIOD on the very first frame after RESET, fresh or after a restarted server', () => {
    const clock = new Clock({ tickPeriodMs: 50 });
    const applier = new FrameApplier(plan, { initialRealm: KITCHEN, clock });
    applier.apply(beaconFrame(500, TickFlags.Reset, [], 200_000), 1000);
    expect([clock.tickPeriodMs, clock.timeScale]).toEqual([200, 0.25]);
    applier.apply(beaconFrame(501, 0, []), 1200);
    expect(clock.offsetMs).toBe(1000);
    applier.apply(beaconFrame(3, TickFlags.Reset, [], 100_000), 5000);
    expect([clock.tickPeriodMs, clock.timeScale, clock.latestTick]).toEqual([100, 0.5, 3]);
  });
});

describe('review 3', () => {
  it('(a) a PAUSED keepalive, a resuming RESET with the held span, a re-announced PERIOD: ends at the running period', () => {
    const clock = new Clock({ tickPeriodMs: 50 });
    const applier = new FrameApplier(plan, { initialRealm: KITCHEN, clock });
    applier.apply(beaconFrame(1, TickFlags.Reset, [], 200_000), 1000);
    for (let t = 2; t <= 10; t++) {
      applier.apply(beaconFrame(t, 0, []), 1000 + (t - 1) * 200);
    }

    applier.apply(header(10, TickFlags.Paused), 2810);
    applier.apply(beaconFrame(11, TickFlags.Reset, [], 5_200_000), 8000);
    expect([clock.isPaused, clock.tickPeriodMs]).toEqual([false, 200]);
    applier.apply(beaconFrame(12, 0, [], 200_000), 8200);
    expect([clock.tickPeriodMs, clock.timeScale, clock.offsetMs]).toEqual([200, 0.25, 8000 - 10 * 200]);
  });

  for (const firstTick of [5, 1_200]) {
    it(`(b) a reconnect on a kept clock maps the new session at its first PERIOD (first tick ${firstTick})`, () => {
      const clock = new Clock({ tickPeriodMs: 50 });
      const applier = new FrameApplier(plan, { initialRealm: KITCHEN, clock });
      applier.apply(beaconFrame(1_000, TickFlags.Reset, [], 200_000), 1000);
      for (let t = 1_001; t <= 1_010; t++) {
        applier.apply(beaconFrame(t, 0, []), 1000 + (t - 1_000) * 200);
      }

      applier.beginSession();
      applier.apply(beaconFrame(firstTick, TickFlags.Reset, [], 50_000), 9000);
      applier.apply(beaconFrame(firstTick + 1, 0, []), 9050);
      expect([clock.tickPeriodMs, clock.timeScale, clock.latestTick, clock.offsetMs]).toEqual([
        50,
        1,
        firstTick + 1,
        9000,
      ]);
    });
  }

  it('(c) PAUSED|PERIOD, the resume, a re-announced PERIOD: ends at the running period', () => {
    const clock = new Clock({ tickPeriodMs: 50 });
    const applier = new FrameApplier(plan, { initialRealm: KITCHEN, clock });
    applier.apply(beaconFrame(1, TickFlags.Reset, [], 100_000), 1000);
    for (let t = 2; t <= 10; t++) {
      applier.apply(beaconFrame(t, 0, []), 1000 + (t - 1) * 100);
    }

    applier.apply(beaconFrame(11, TickFlags.Paused, [], 2_000_000), 3900);
    expect([clock.isPaused, clock.tickPeriodMs]).toEqual([true, 100]);
    applier.apply(beaconFrame(12, 0, [], 4_000_000), 7900);
    applier.apply(beaconFrame(13, 0, [], 100_000), 8000);
    expect([clock.isPaused, clock.tickPeriodMs, clock.timeScale]).toEqual([false, 100, 0.5]);
  });
});

describe('ACKS RATE_LIMITED run', () => {
  // acks-rate-limited-run: the .NET golden of an overflowed ring acknowledged as one run across the seq wrap,
  // (65520, RATE_LIMITED) then (17, RATE_LIMITED_THROUGH): the call log equals the reference, and the applier keeps both.
  it('golden acks-rate-limited-run decodes to the reference log and applies as two records', () => {
    const vector = goldenJson('acks-rate-limited-run') as { catalog: string; log: LogEntry[] };
    const runPlan = CatalogPlan.compile(parseCatalog(goldenBin(vector.catalog)));
    const sink = new RecordingSink();
    new TickReader(runPlan).read(goldenBin('acks-rate-limited-run'), sink);
    expect(sink.log).toEqual(vector.log);

    const applier = new FrameApplier(runPlan, { initialRealm: KITCHEN });
    applier.apply(goldenBin('acks-rate-limited-run'));
    const acks = applier.acks;
    expect([acks.count, acks.seq[0], acks.reason[0], acks.seq[1], acks.reason[1]]).toEqual([
      2,
      65_520,
      AckReason.RateLimited,
      17,
      AckReason.RateLimitedThrough,
    ]);
  });

  // A RATE_LIMITED run across the seq wrap, (65534, 1) … (2, 8), holding a per-seq rejection and a PAUSED run inside it,
  // which the golden does not carry: the decoder keeps every record in wire order for the reader to apply the precedence
  // (per-seq, then PAUSED, then RATE_LIMITED).
  it('decodes a run across the wrap in wire order, with the records it holds', () => {
    expect(AckReason.RateLimitedThrough).toBe(8);
    const message = Uint8Array.of(
      ...[0x02, 0x05, 0x00, 0x00, 0x00, 0x00], // TICK 5
      ...[0x07, 0x10, 0x05], // ACKS, 16 bytes, 5 records
      ...[0xfe, 0xff, 0x01], // 65 534 RATE_LIMITED
      ...[0xff, 0xff, 0x02], // 65 535 REJECTED
      ...[0x00, 0x00, 0x06], // 0 PAUSED
      ...[0x01, 0x00, 0x07], // 1 PAUSED_THROUGH
      ...[0x02, 0x00, 0x08], // 2 RATE_LIMITED_THROUGH
    );
    const applier = new FrameApplier(plan, { initialRealm: KITCHEN });
    applier.apply(message);
    const acks = applier.acks;
    const records: number[][] = [];
    for (let i = 0; i < acks.count; i++) {
      records.push([acks.seq[i]!, acks.reason[i]!]);
    }

    expect(records).toEqual([
      [65_534, AckReason.RateLimited],
      [65_535, AckReason.Rejected],
      [0, AckReason.Paused],
      [1, AckReason.PausedThrough],
      [2, AckReason.RateLimitedThrough],
    ]);
  });
});

describe('review 4', () => {
  // A reconnect while held: WELCOME + a PAUSED keepalive and no frame until a step or resume. The kept clock is not reset
  // at beginSession(), so render time stays frozen at the old newest tick; the session's first frame maps it fresh.
  it('keeps the frozen render across a reconnect while held, until the first frame', () => {
    const clock = new Clock({ tickPeriodMs: 50 });
    const applier = new FrameApplier(plan, { initialRealm: KITCHEN, clock });
    for (let t = 1; t <= 40; t++) {
      applier.apply(beaconFrame(t, t === 1 ? TickFlags.Reset : 0, []), t * 50);
    }

    applier.apply(header(40, TickFlags.Paused), 2010);
    for (let now = 2010; now < 3000; now += 16) {
      clock.update(now);
    }

    expect(clock.renderTick).toBe(40);
    applier.beginSession();
    applier.apply(header(40, TickFlags.Paused), 5000);
    for (let now = 5000; now < 6000; now += 16) {
      clock.update(now);
    }

    expect([clock.renderTick, clock.latestTick, clock.isPaused]).toEqual([40, 40, true]);
    applier.apply(beaconFrame(41, TickFlags.Reset | TickFlags.Paused, [], 50_000), 7000);
    clock.update(7000);
    expect([clock.latestTick, clock.renderTick]).toEqual([41, 41]);
    expect(clock.subTickPhase(7000)).toBeNaN();
  });
});
