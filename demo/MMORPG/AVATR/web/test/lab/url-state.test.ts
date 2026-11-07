import { describe, expect, it } from 'vitest';
import { DEFAULT_STATE, parseState, serializeState } from '../../src/lab/url-state';

describe('url state', () => {
  it('round-trips character, clip, speed, pause and camera', () => {
    const s = { character: 'kk.mm6.orcbrute', clip: 'Walking_A', speed: 0.5, paused: true, count: 50, retarget: false, shadows: false, merge: true, direct: true, freeze: true, px: 150, inst: true, custom: true, models: 10, weapons: true, scenario: 'hit-spam', lod: 2, lodT: 6, twin: true, regions: 'debug', weapon: 'kk.mm4.gun', sheath: true, cam: [1.5, 1.1, 7.25, 0.1, 2.05, -3] as const };
    expect(parseState(serializeState(s))).toEqual(s);
  });
  it('defaults on an empty or malformed query', () => {
    expect(parseState('')).toEqual(DEFAULT_STATE);
    expect(parseState('?speed=abc&cam=1,2').speed).toBe(1);
    expect(parseState('?cam=1,2').cam).toBeNull();
    expect(parseState('?n=0').count).toBe(1);
    expect(parseState('?n=99999').count).toBe(4096);
  });

  it('keeps the parameters it does not own (experiment flags survive the rewrite), replaces the ones it owns', () => {
    const s = { ...DEFAULT_STATE, count: 7 };
    const out = new URLSearchParams(serializeState(s, '?charrecv=0&shadowd=40&n=3&street=150&char=old'));
    expect(out.get('charrecv')).toBe('0');
    expect(out.get('shadowd')).toBe('40');
    expect(out.get('street')).toBe('150');
    expect(out.get('n')).toBe('7'); // owned: the state wins
    expect(out.get('char')).toBe(s.character);
    expect(parseState(serializeState(s, '?charrecv=0'))).toEqual(s);
  });
});
