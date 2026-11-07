/**
 * Per-frame packing of the multi-draw sub-draws (pure: no Babylon, unit-tested). For one class mesh (a batch) it walks the
 * template ranges merged into it and, for each range with instances this frame, writes one sub-draw: index count and
 * offset, instance count, and the first slot (direct) or first index entry (indexed) into the base table.
 *
 * - Casters first: each sub-draw's instances are packed casters-then-the-rest, so the shadow pass draws a PREFIX
 *   (`shadowInstances`) of the same sub-draw.
 * - Twin split (tier-based reception): a batch takes only the instances whose recv flag equals its `takes` (−1 = all).
 * - Indexed entries (one record, N parts): the instance texture holds records at slots [0, R); an indexed template's
 *   entries are record ids written into the index list, and the base table's second channel says "indexed" (1).
 * - Overflow is counted (`dropped`), never silent.
 */

export const MAX_DRAWS = 1024;

/** One template's instances this frame, as the caller culled them. */
export interface FrameView {
  count: number;
  /** 1 = into the shadow map (the shadow pass draws the casters-first prefix). */
  readonly casts: Uint8Array;
  /** 1 = receives shadows; read only by batches with a twin (tier-based reception). */
  readonly recv: Uint8Array;
  /** This frame's entries are record ids (`refs`) rather than full instances. */
  indexed: boolean;
  readonly refs: Int32Array;
}

/** A template's index range inside a class mesh. */
export interface PackRange<T> {
  readonly template: T;
  readonly indexStart: number;
  readonly indexCount: number;
}

/** A batch's per-frame draw arrays (sized to its range count). */
export interface PackBatch<T> {
  readonly ranges: readonly PackRange<T>[];
  /** RGBA per sub-draw: r = first slot / first index entry, g = 1 when indexed. */
  readonly base: Float32Array;
  readonly counts: Int32Array;
  readonly offsets: Int32Array;
  readonly instances: Int32Array;
  readonly shadowInstances: Int32Array;
  draws: number;
  /** 1 = receivers only, 0 = non-receivers only, −1 = all. */
  readonly takes: number;
}

/** Running state across the batches of one frame (slots and index entries run on from batch to batch). */
export interface PackCursor {
  slot: number;
  idx: number;
  dropped: number;
}

export interface PackTargets {
  readonly slots: number;
  readonly idxCap: number;
  /** Writes instance `i` of the frame view's template into instance slot `slot`. */
  writeSlot(slot: number, i: number): void;
  /** The index list (record ids as floats). */
  readonly idx: Float32Array;
}

/**
 * Packs one batch. `frame(t)` gives each template's view; `targets.writeSlot` writes a full instance. Returns whether the
 * batch draws anything this frame.
 */
export function packBatch<T>(
  b: PackBatch<T>,
  frame: (t: T) => FrameView | null,
  bindWriter: (t: T) => void,
  cur: PackCursor,
  targets: PackTargets,
): boolean {
  let d = 0;
  const ranges = b.ranges;
  for (let ri = 0; ri < ranges.length; ri++) {
    const r = ranges[ri] as PackRange<T>;
    const f = frame(r.template);
    const k = f?.count ?? 0;
    if (!f || k === 0) {
      continue;
    }
    if (d >= MAX_DRAWS || (f.indexed ? cur.idx + k > targets.idxCap : cur.slot + k > targets.slots)) {
      cur.dropped += k;
      continue;
    }
    const first = f.indexed ? cur.idx : cur.slot;
    b.counts[d] = r.indexCount;
    b.offsets[d] = r.indexStart * 4;
    b.base[d * 4] = first;
    b.base[d * 4 + 1] = f.indexed ? 1 : 0;
    if (!f.indexed) {
      bindWriter(r.template);
    }
    let casters = 0;
    for (let pass = 0; pass < 2; pass++) {
      for (let i = 0; i < k; i++) {
        if ((f.casts[i] === 1) !== (pass === 0)) {
          continue;
        }
        if (b.takes >= 0 && f.recv[i] !== b.takes) {
          continue; // the other batch of the pair draws it
        }
        if (pass === 0) {
          casters++;
        }
        if (f.indexed) {
          targets.idx[cur.idx++] = f.refs[i] as number;
        } else {
          targets.writeSlot(cur.slot++, i);
        }
      }
    }
    const drawn = (f.indexed ? cur.idx : cur.slot) - first;
    b.instances[d] = drawn;
    b.shadowInstances[d] = casters;
    if (drawn > 0) {
      d++;
    }
  }
  b.draws = d;
  return d > 0;
}
