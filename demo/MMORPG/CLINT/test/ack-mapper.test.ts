import { describe, expect, it } from 'vitest';
import { AckMapper } from '../src/net/ack-mapper';

/** The SDK's u16 counter (CommandQueue.nextSeqTaken: (seq + 1) & 0xffff). */
function sdkCounter(start: number) {
  let s = start;
  return () => {
    const v = s;
    s = (s + 1) & 0xffff;
    return v;
  };
}

describe('AckMapper (u16 wire seq ↔ predictor seq)', () => {
  it('maps acks across the u16 wrap (~36 min at 30 Hz): no mismatch, exact predictor seqs', () => {
    const m = new AckMapper();
    const next = sdkCounter(1);
    const lag = 3; // the server acks 3 inputs behind the last send
    const sdkOf: number[] = [];
    let wrong = 0;
    for (let pred = 1; pred <= 70_000; pred++) {
      const s = next();
      m.onSent(s, pred);
      sdkOf[pred] = s;
      if (pred > lag && m.toPredictor(sdkOf[pred - lag]!) !== pred - lag) wrong++;
    }
    expect(wrong).toBe(0);
    expect(m.mismatches).toBe(0);
    // Right across the wrap: the send after 65 535 is 0.
    expect(sdkOf[65_535]).toBe(65_535);
    expect(sdkOf[65_536]).toBe(0);
  });

  it('an ack sent just before the wrap maps behind a send just after it', () => {
    const m = new AckMapper();
    const next = sdkCounter(65_530);
    for (let pred = 1; pred <= 10; pred++) m.onSent(next(), pred); // sdk 65530..65535, 0..3
    expect(m.toPredictor(65_534)).toBe(5);
    expect(m.toPredictor(2)).toBe(9);
  });

  it('a skipped SDK seq is counted and re-based, later acks map with the new offset', () => {
    const m = new AckMapper();
    m.onSent(1, 1);
    m.onSent(2, 2);
    m.onSent(4, 3); // the SDK consumed 3 for something the predictor never saw
    expect(m.mismatches).toBe(1);
    expect(m.toPredictor(4)).toBe(3);
  });

  it('reset (new session) forgets the offset: acks before the first send map to NaN', () => {
    const m = new AckMapper();
    m.onSent(500, 1);
    m.reset();
    expect(m.started).toBe(false);
    expect(Number.isNaN(m.toPredictor(0))).toBe(true);
    m.onSent(1, 1); // the new session restarts at 1
    expect(m.toPredictor(1)).toBe(1);
  });
});
