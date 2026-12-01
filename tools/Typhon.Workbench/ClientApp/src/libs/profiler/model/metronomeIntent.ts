/**
 * The metronome wait's intent class, as `SchedulerMetronomeWait` and `TickSummary.MetronomeIntentClass` carry it (wire values, never renumber):
 * 0 = CatchUp (the target was already past), 1 = Throttled (multiplier > 1), 2 = Headroom (normal idle), 3 = Unpaced (the target was "now" by design —
 * a step out of a hold, or time scale +∞; tick control, #1695). Before 3 existed, steps and unpaced ticks were misreported as CatchUp debt.
 */
export type MetronomeIntent = 'CatchUp' | 'Throttled' | 'Headroom' | 'Unpaced';

const INTENTS: readonly MetronomeIntent[] = ['CatchUp', 'Throttled', 'Headroom', 'Unpaced'];

/** Decodes the wire byte; out-of-range or missing values return `null` so a renderer can suppress the chip rather than guess. */
export function decodeMetronomeIntent(raw: unknown): MetronomeIntent | null {
  const n = typeof raw === 'number' ? raw : Number(raw as string);
  return Number.isInteger(n) && n >= 0 && n < INTENTS.length ? INTENTS[n] : null;
}

/** A tooltip label: the intent's name, or `?N` for a value this client does not know. */
export function metronomeIntentLabel(raw: number): string {
  return decodeMetronomeIntent(raw) ?? `?${raw}`;
}
