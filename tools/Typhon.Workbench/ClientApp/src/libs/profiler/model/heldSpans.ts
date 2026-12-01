/**
 * A span of time the engine was held (tick control, #1695): from the `RuntimeControl` record that reported Paused to the next `TickStart`. Absolute µs, the
 * timeline's own coordinates.
 */
export interface HeldSpan {
  startUs: number;
  endUs: number;
}

/** The slice of a tick summary a held span is derived from. Numbers may arrive as numeric strings from the generated DTOs. */
export interface HeldSpanSummary {
  startUs: number | string;
  heldBeforeUs?: number | string;
}

/**
 * The held spans of a session, from its tick summaries: the cache builder folds each hold into the summary of the tick that ended it
 * (`heldBeforeUs`), so a span is `[startUs − heldBeforeUs, startUs]`. Returned in time order, the same in a replay and a live session — the data is
 * folded server-side from the recorded `RuntimeControl` records either way.
 */
export function heldSpansFromSummaries(summaries: readonly HeldSpanSummary[] | null | undefined): HeldSpan[] {
  if (!summaries) return [];
  const spans: HeldSpan[] = [];
  for (const s of summaries) {
    const held = Number(s.heldBeforeUs ?? 0);
    if (!(held > 0)) continue;
    const endUs = Number(s.startUs);
    spans.push({ startUs: endUs - held, endUs });
  }
  spans.sort((a, b) => a.startUs - b.startUs);
  return spans;
}

/** "held 3.2 s" / "held 450 ms" — the band's label. */
export function formatHeldSpan(span: HeldSpan): string {
  const us = span.endUs - span.startUs;
  if (us >= 1_000_000) return `held ${(us / 1_000_000).toFixed(1)} s`;
  if (us >= 1_000) return `held ${Math.round(us / 1_000)} ms`;
  return `held ${Math.round(us)} µs`;
}
