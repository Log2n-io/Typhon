import { describe, expect, it } from 'vitest';
import { MAX_DRAWS, packBatch, type FrameView, type PackBatch, type PackCursor, type PackRange, type PackTargets } from '../src/pack';

type T = string;

function batch(ranges: PackRange<T>[], takes = -1): PackBatch<T> {
  const n = ranges.length;
  return { ranges, base: new Float32Array(Math.max(n, 1) * 4), counts: new Int32Array(n), offsets: new Int32Array(n), instances: new Int32Array(n), shadowInstances: new Int32Array(n), draws: 0, takes };
}

function view(casts: number[], recv?: number[], refs?: number[]): FrameView {
  return { count: casts.length, casts: Uint8Array.from(casts), recv: Uint8Array.from(recv ?? casts.map(() => 1)), indexed: !!refs, refs: Int32Array.from(refs ?? []) };
}

/** Targets that record which (template, instance) landed in which slot. */
function targets(slots: number, idxCap = 64): PackTargets & { written: string[]; bind: (t: T) => void } {
  const written: string[] = [];
  let cur = '';
  const t = {
    slots,
    idxCap,
    idx: new Float32Array(idxCap),
    written,
    writeSlot: (slot: number, i: number) => {
      written[slot] = `${cur}#${String(i)}`;
    },
    bind: (tpl: T) => {
      cur = tpl;
    },
  };
  return t;
}

const cursor = (): PackCursor => ({ slot: 0, idx: 0, dropped: 0 });

describe('packBatch', () => {
  it('one sub-draw per range with instances; casters first so the shadow pass draws a prefix', () => {
    const b = batch([{ template: 'a', indexStart: 0, indexCount: 30 }, { template: 'b', indexStart: 30, indexCount: 12 }, { template: 'c', indexStart: 42, indexCount: 6 }]);
    const frames: Record<T, FrameView> = { a: view([0, 1, 0, 1]), b: view([]), c: view([1]) };
    const tg = targets(16);
    const c = cursor();
    expect(packBatch(b, (t) => frames[t] ?? null, tg.bind, c, tg)).toBe(true);
    expect(b.draws).toBe(2); // b had no instance: no sub-draw
    expect([...b.counts.slice(0, 2)]).toEqual([30, 6]);
    expect([...b.offsets.slice(0, 2)]).toEqual([0, 42 * 4]); // byte offsets, uint32 indices
    expect([...b.instances.slice(0, 2)]).toEqual([4, 1]);
    expect([...b.shadowInstances.slice(0, 2)]).toEqual([2, 1]);
    expect(tg.written.slice(0, 5)).toEqual(['a#1', 'a#3', 'a#0', 'a#2', 'c#0']); // casters (1, 3) first
    expect(b.base[0]).toBe(0);
    expect(b.base[4]).toBe(4); // second sub-draw starts after the first's 4 slots
    expect(c.slot).toBe(5);
  });

  it('twin split: each batch of the pair takes only its receivers / non-receivers', () => {
    const r: PackRange<T>[] = [{ template: 'a', indexStart: 0, indexCount: 3 }];
    const f = view([1, 1, 0, 1], [1, 0, 0, 1]);
    const tg = targets(16);
    const c = cursor();
    const recv = batch(r, 1);
    const norecv = batch(r, 0);
    packBatch(recv, () => f, tg.bind, c, tg);
    packBatch(norecv, () => f, tg.bind, c, tg);
    expect(recv.instances[0]).toBe(2); // #0, #3
    expect(norecv.instances[0]).toBe(2); // #1 (caster), #2
    expect(norecv.shadowInstances[0]).toBe(1);
    expect(norecv.base[0]).toBe(2); // slots run on across batches
    expect(tg.written.slice(0, 4)).toEqual(['a#0', 'a#3', 'a#1', 'a#2']);
  });

  it('indexed entries go to the index list with base.g = 1 and write no slot', () => {
    const b = batch([{ template: 'part', indexStart: 0, indexCount: 9 }]);
    const tg = targets(4);
    const c: PackCursor = { slot: 3, idx: 0, dropped: 0 }; // three records already at slots 0-2
    packBatch(b, () => view([1, 0, 1], undefined, [2, 0, 1]), tg.bind, c, tg);
    expect(b.base[0]).toBe(0);
    expect(b.base[1]).toBe(1);
    expect([...tg.idx.slice(0, 3)]).toEqual([2, 1, 0]); // casters (records 2, 1) first
    expect(b.shadowInstances[0]).toBe(2);
    expect(tg.written.length).toBe(0);
    expect(c.slot).toBe(3);
  });

  it('overflow is counted, never silent: slot capacity, index capacity and MAX_DRAWS', () => {
    const tg = targets(3, 2);
    const c = cursor();
    const b = batch([{ template: 'a', indexStart: 0, indexCount: 3 }, { template: 'b', indexStart: 3, indexCount: 3 }, { template: 'p', indexStart: 6, indexCount: 3 }]);
    const frames: Record<T, FrameView> = { a: view([1, 1]), b: view([1, 1]), p: view([1, 1, 1], undefined, [0, 0, 0]) };
    packBatch(b, (t) => frames[t] ?? null, tg.bind, c, tg);
    expect(b.draws).toBe(1); // a fits (2 of 3 slots); b (2 more) does not; p (3 entries) exceeds the index list (2)
    expect(c.dropped).toBe(5);
    const many: PackRange<T>[] = Array.from({ length: MAX_DRAWS + 3 }, (_, i) => ({ template: `t${String(i)}`, indexStart: i, indexCount: 1 }));
    const big = batch(many);
    const c2 = cursor();
    const tg2 = targets(5000);
    packBatch(big, () => view([1]), tg2.bind, c2, tg2);
    expect(big.draws).toBe(MAX_DRAWS);
    expect(c2.dropped).toBe(3);
  });
});
