import { describe, expect, it } from 'vitest';
import { isInstantKind } from '../chunkDecoder';
import { TraceEventKind } from '@/libs/profiler/model/types';

// `isInstantKind` is a hand-maintained MIRROR of the C# ladder in
// `src/Typhon.Profiler/TraceEventKind.cs` (`TraceEventKindExtensions.IsSpan`). Nothing in the build ties the two
// together, so a kind added on the engine side drifts here silently: the record still parses (`pos += size` keeps
// everything aligned) but 25 bytes of payload are read as a span header, producing a fabricated duration and
// parent/child links, and the event renders as a phantom span named `Kind[N]`.
//
// The engine side has its own guard — TraceEventShapeConsistencyTests cross-checks every `[TraceEvent(Shape = …)]`
// declaration against IsSpan by reflection. This is the client half: the instant list transcribed from that ladder,
// so a divergence fails here rather than in someone's timeline.
//
// Source of truth, in ladder order (C# returns false ⇒ instant):
//   <10 · 11 · 76, 77 · 36 · 65-73 · 90-116 · 127-135, 137, 140-142, 144, 145 · 146-148, 151, 153, 154, 156-158, 161, 162 ·
//   166-172 · 176, 178, 180, 182, 183, 185, 186 · 191, 197, 200, 202, 203, 206-208, 211-213 ·
//   217, 218, 220, 225, 228, 233, 234 · 236-240 · 242, 244 · 247, 248 · 254
const INSTANT_KINDS: readonly number[] = [
  0, 1, 2, 3, 4, 5, 6, 7, 8, 9,
  // RuntimeControl (11, #1695): an instant above 9 because every instant below 10 was taken; its neighbour 10 is a span.
  11,
  36, 76, 77,
  // #911 — 65/66 are instants wedged among spans (60-64), so they need a point carve-out exactly like 36 does. 67
  // joined them in #WB-05 (the per-realm shape record), which is why it moved out of the span list below, and 68/69
  // in #WB-02 (push replication's server record and its per-session rows). Neither was in EITHER list before that
  // change, so this test would not have caught them — the same gap that let kind 67 decode as a span once. 70 (per-realm
  // rates) was carved out in the decoder without joining this list, which is that gap a third time; 71-73 are #1038 D-2's
  // per-session records.
  65, 66, 67, 68, 69, 70, 71, 72, 73,
  90, 100, 116,
  127, 131, 135, 137, 140, 142, 144, 145,
  146, 147, 148, 151, 153, 154, 156, 157, 158, 161, 162,
  166, 169, 172,
  176, 178, 180, 182, 183, 185, 186,
  191, 197, 200, 202, 203, 206, 207, 208, 211, 212, 213,
  217, 218, 220, 225, 228, 233, 234,
  // Request correlation's lifecycle instants (#1517), between the 235 span below and the 241 span.
  236, 237, 238, 239, 240,
  242, 244,
  247, 248,
  254,
];

// Deliberately sampled from ranges the ladder does NOT carve out — several sit immediately beside an instant, which is
// where an off-by-one in a range check would land.
const SPAN_KINDS: readonly number[] = [
  10, 20, 23, 30, 31, 32, 33, 34, 35, 40, 41,
  // The backup spans (#1416).
  44, 45, 46, 47, 48, 49,
  // 60-64 are spans; 64 (#911 SpatialRepairUnit) sits directly below the 65/66 instants above, which is where an
  // off-by-one in the new carve-out would land.
  60, 61, 62, 63, 64,
  // 74 (BackupArchiveSegment, #1418) sits directly above the 65-73 run and 75 is GcSuspension.
  74, 75,
  // 79 (DataIndexRebuild, #1588) sits directly above the 76/77 instants.
  79,
  117, 126, 136, 138, 139, 143,
  149, 150, 152, 155, 159, 160, 163, 164, 165,
  173, 174, 175, 177, 179, 181, 184,
  187, 190, 192, 196, 198, 199, 201, 204, 205, 209, 210,
  214, 216, 219, 221, 226, 227, 229, 232,
  // 235 (ExternalRequest, #1517) sits directly below the 236-240 instants.
  235, 241, 243, 245,
];

describe('isInstantKind — mirror of the C# IsSpan ladder', () => {
  it.each(INSTANT_KINDS)('kind %i is an instant', (kind) => {
    expect(isInstantKind(kind)).toBe(true);
  });

  it.each(SPAN_KINDS)('kind %i is a span', (kind) => {
    expect(isInstantKind(kind)).toBe(false);
  });

  it('RuntimeControl (11) is an instant, unlike its span neighbour SchedulerChunk (10)', () => {
    expect(isInstantKind(TraceEventKind.RuntimeControl)).toBe(true);
    expect(isInstantKind(TraceEventKind.SchedulerChunk)).toBe(false);
  });

  it('EcsSpawnBatch (36) is an instant, unlike its span neighbours', () => {
    // The regression: declared Shape = Instant on the producer (#620) but absent from both ladders, so it decoded as a
    // span and showed up on a thread lane as `Kind[36]` with a fabricated duration.
    expect(isInstantKind(TraceEventKind.EcsSpawnBatch)).toBe(true);
    expect(isInstantKind(TraceEventKind.EcsSpawn)).toBe(false);
    expect(isInstantKind(TraceEventKind.EcsDestroy)).toBe(false);
  });
});
