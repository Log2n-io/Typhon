import { describe, expect, it } from 'vitest';
import { decodeMetronomeIntent, metronomeIntentLabel } from '../metronomeIntent';
import { decodeMetronomeIntentClass } from '@/panels/CriticalPath/criticalPath';

describe('metronome wait intent', () => {
  it('decodes the four wire values, Unpaced (3, tick control) included', () => {
    expect([0, 1, 2, 3].map(decodeMetronomeIntent)).toEqual(['CatchUp', 'Throttled', 'Headroom', 'Unpaced']);
    expect(decodeMetronomeIntent('3')).toBe('Unpaced');
  });

  it('suppresses unknown values instead of guessing, and labels them as such', () => {
    expect(decodeMetronomeIntent(4)).toBeNull();
    expect(decodeMetronomeIntent(undefined)).toBeNull();
    expect(decodeMetronomeIntent(1.5)).toBeNull();
    expect(metronomeIntentLabel(9)).toBe('?9');
    expect(metronomeIntentLabel(3)).toBe('Unpaced');
  });

  it('the Critical Path decoder shares the mapping', () => {
    expect(decodeMetronomeIntentClass(3)).toBe('Unpaced');
  });
});
