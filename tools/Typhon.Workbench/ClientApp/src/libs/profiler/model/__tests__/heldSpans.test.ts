import { describe, expect, it } from 'vitest';
import { formatHeldSpan, heldSpansFromSummaries } from '../heldSpans';
import { drawHeldBands } from '@/libs/profiler/canvas/timeArea';
import type { StudioTheme } from '@/libs/profiler/canvas/theme';

describe('held spans (tick control, spec §7.5)', () => {
  it('derives one span per tick that followed a hold, ending at that tick, in time order', () => {
    const spans = heldSpansFromSummaries([
      { startUs: '9000000', heldBeforeUs: '3000000' }, // numeric strings, as the generated DTOs allow
      { startUs: 1_000, heldBeforeUs: 0 },
      { startUs: 2_000 },
      { startUs: 500_000, heldBeforeUs: 100_000 },
    ]);
    expect(spans).toEqual([
      { startUs: 400_000, endUs: 500_000 },
      { startUs: 6_000_000, endUs: 9_000_000 },
    ]);
  });

  it('has nothing to draw without summaries', () => {
    expect(heldSpansFromSummaries(null)).toEqual([]);
    expect(heldSpansFromSummaries(undefined)).toEqual([]);
  });

  it('labels a band by its length', () => {
    expect(formatHeldSpan({ startUs: 0, endUs: 3_200_000 })).toBe('held 3.2 s');
    expect(formatHeldSpan({ startUs: 0, endUs: 450_000 })).toBe('held 450 ms');
    expect(formatHeldSpan({ startUs: 0, endUs: 300 })).toBe('held 300 µs');
  });
});

describe('drawHeldBands', () => {
  function recordingContext() {
    const rects: Array<[number, number, number, number]> = [];
    const texts: string[] = [];
    const ctx = {
      fillStyle: '',
      font: '',
      textAlign: 'left',
      textBaseline: 'top',
      fillRect: (x: number, y: number, w: number, h: number) => rects.push([x, y, w, h]),
      fillText: (t: string) => texts.push(t),
      measureText: (t: string) => ({ width: t.length * 6 }),
    } as unknown as CanvasRenderingContext2D;
    return { ctx, rects, texts };
  }

  const theme = { mutedForeground: '#64748b' } as StudioTheme;
  // 1 px per µs, content starting at x = 100 (the gutter), view = [0, 1000] µs.
  const band = {
    visStartUs: 0,
    visEndUs: 1_000,
    gutterWidth: 100,
    width: 1_100,
    height: 300,
    top: 30,
    pxOfUs: (us: number) => 100 + us,
  };

  it('draws the spans that intersect the view, clipped to the content area, below the ruler', () => {
    const { ctx, rects, texts } = recordingContext();
    const drawn = drawHeldBands(
      ctx,
      [
        { startUs: -500, endUs: 200 }, // starts left of the view: clipped at the gutter
        { startUs: 400, endUs: 900 },
        { startUs: 2_000, endUs: 3_000 }, // outside the view
      ],
      band,
      theme,
    );
    expect(drawn).toBe(2);
    // The tint of each band spans the full height below the ruler.
    expect(rects.filter((r) => r[1] === 30 && r[3] === 270).length).toBeGreaterThanOrEqual(2);
    expect(rects[0][0]).toBe(100); // clipped to the gutter, never painted over it
    expect(texts).toContain('held 500 µs');
  });

  it('omits the label where it does not fit, and draws nothing sub-pixel', () => {
    const { ctx, texts } = recordingContext();
    const drawn = drawHeldBands(
      ctx,
      [
        { startUs: 10, endUs: 20 },
        { startUs: 30, endUs: 30.5 },
      ],
      band,
      theme,
    );
    expect(drawn).toBe(1);
    expect(texts).toEqual([]);
  });
});
