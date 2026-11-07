import { describe, expect, it } from 'vitest';
import { multiDrawDefines } from '@mmorpg/rendr';
import { AVATR_LAYOUT, writeAvatrInstance } from '../../src/babylon/multidraw';
import type { FrameData } from '../../src/babylon/instanced';

// The directive, packing and Babylon pin tests live in RENDR (the core moved there); this checks AVATR's own layout:
// the 11 texels DynSkinPlugin reads back through RENDR's mdTexel(k).
describe('AVATR instance layout on the RENDR core', () => {
  it('is 11 texels: placement 0-3, tint + bone row 4, region colours 5-7, VAT 8-10', () => {
    expect(multiDrawDefines(AVATR_LAYOUT)).toEqual({ MDRAW_SPR: 128, MDRAW_TPS: 11 });
    const n = 2;
    const f: FrameData = {
      count: n,
      matrices: Float32Array.from({ length: 16 * n }, (_, i) => i),
      rows: Float32Array.from([7, 9]),
      tint: Float32Array.from([0.1, 0.2, 0.3, 1, 0.4, 0.5, 0.6, 1]),
      cols: [0, 1, 2].map((c) => Float32Array.from({ length: 4 * n }, (_, i) => 100 * (c + 1) + i)),
      vat: Float32Array.from({ length: 12 * n }, (_, i) => 1000 + i),
      casts: new Uint8Array(n),
      recv: new Uint8Array(n),
      refs: new Int32Array(n),
      indexed: false,
    };
    const dst = new Float32Array(11 * 4 + 3);
    writeAvatrInstance(f, 1, dst, 3);
    expect(Array.from(dst.slice(3, 19))).toEqual(Array.from({ length: 16 }, (_, i) => 16 + i)); // instance 1's matrix
    expect(Array.from(dst.slice(19, 23)).map((v) => +v.toFixed(3))).toEqual([0.4, 0.5, 0.6, 9]); // tint rgb + bone row
    expect(dst[23]).toBe(104); // colour texel 0 of instance 1
    expect(dst[35]).toBe(1012); // VAT starts at texel 8: instance 1's first VAT float
    expect(dst[46]).toBe(1023);
  });
});
