import { describe, expect, it } from 'vitest';
import { AbstractEngine } from '@babylonjs/core/Engines/abstractEngine';
import { Mesh } from '@babylonjs/core/Meshes/mesh';
import { ThinEngine } from '@babylonjs/core/Engines/thinEngine';
import { MD_VERTEX_DEFINITIONS, MD_VERTEX_MAIN_BEGIN, multiDrawDefines, slotsPerRow, withDrawIdExtension } from '../src/shader';
import { TINT_WHITE, packTint, writeStatic, writeStaticYaw } from '../src/static-plugin';

describe('multi-draw shader directive', () => {
  it('puts the extension first when the engine adds #version later', () => {
    const out = withDrawIdExtension('precision highp float;\nvoid main(){ int d = gl_DrawID; }');
    expect(out.startsWith('#extension GL_ANGLE_multi_draw : require\n')).toBe(true);
  });
  it('puts it right after an existing #version line, once', () => {
    const out = withDrawIdExtension('#version 300 es\nprecision highp float;\n');
    expect(out.split('\n').slice(0, 2)).toEqual(['#version 300 es', '#extension GL_ANGLE_multi_draw : require']);
    expect(withDrawIdExtension(out)).toBe(out);
  });
});

describe('instance layout', () => {
  it('defines the row geometry the chunks read; refuses layouts the texture cannot hold', () => {
    expect(multiDrawDefines({ texelsPerSlot: 11 })).toEqual({ MDRAW_SPR: 128, MDRAW_TPS: 11 });
    expect(multiDrawDefines({ texelsPerSlot: 5, slotsPerRow: 256 })).toEqual({ MDRAW_SPR: 256, MDRAW_TPS: 5 });
    expect(() => slotsPerRow({ texelsPerSlot: 3 })).toThrow(/placement/);
    expect(() => slotsPerRow({ texelsPerSlot: 40 })).toThrow(/4096/); // 128 × 40
  });
  it('the chunks address texel k of slot s at ((s % SPR) × TPS + k, s / SPR) and read the index list when base.g = 1', () => {
    expect(MD_VERTEX_DEFINITIONS).toContain('(mdSlot % MDRAW_SPR) * MDRAW_TPS + k, mdSlot / MDRAW_SPR');
    expect(MD_VERTEX_MAIN_BEGIN).toContain('gl_DrawID');
    expect(MD_VERTEX_MAIN_BEGIN).toContain('mdB.g > 0.5');
  });
});

describe('static instance writers', () => {
  it('writeStaticYaw = scale × RotationY × translation in Babylon row-major layout, then uv offset and packed tint', () => {
    const a = new Float32Array(20);
    writeStaticYaw(a, 0, 1, 2, 3, Math.PI / 2, 2, 0.25, 0.5, packTint(1, 0, 0.5));
    // RotationY(π/2) row 0 = (cos, 0, −sin) = (0, 0, −1), × scale 2
    expect(a[0]).toBeCloseTo(0, 6);
    expect(a[2]).toBeCloseTo(-2, 6);
    expect(a[8]).toBeCloseTo(2, 6);
    expect(a[5]).toBe(2);
    expect([a[12], a[13], a[14], a[15]]).toEqual([1, 2, 3, 1]);
    expect([a[16], a[17]]).toEqual([0.25, 0.5]);
    expect(a[18]).toBe(255 * 65536 + 128);
    const b = new Float32Array(24);
    writeStatic(b, 4, Array.from({ length: 16 }, (_, i) => i), 1, 2, 1, 1, 1, 4);
    expect([b[4], b[19], b[20], b[23]]).toEqual([0, 15, 1, 4]);
    expect(b[22]).toBe(TINT_WHITE);
  });

  it('a packed tint survives float32 exactly and decodes with int(v) (the shader rule), every channel', () => {
    const f = new Float32Array(1);
    for (const [r, g, bl] of [[255, 255, 255], [255, 0, 1], [1, 2, 3], [128, 127, 254], [0, 0, 0]] as const) {
      f[0] = packTint(r / 255, g / 255, bl / 255);
      const t = Math.trunc(f[0] as number); // GLSL int(v)
      expect([(t >> 16) & 255, (t >> 8) & 255, t & 255]).toEqual([r, g, bl]);
    }
  });

  it('tintMax: channels up to tintMax round-trip within one step (tintMax / 255); default 1 is the 0.1.1 encoding', () => {
    expect(packTint(0.2, 0.5, 1)).toBe(packTint(0.2, 0.5, 1, 1));
    expect(packTint(1, 1, 1, 2)).toBe(128 * 65536 + 128 * 256 + 128);
    for (const x of [1.14, 1.1, 0.9, 2, 0]) {
      const t = packTint(x, x, x, 2);
      for (const c of [(t >> 16) & 255, (t >> 8) & 255, t & 255]) {
        expect(Math.abs((c * 2) / 255 - x)).toBeLessThanOrEqual(1 / 255 + 1e-9);
      }
    }
    expect(packTint(3, 3, 3, 2)).toBe(TINT_WHITE); // clamped at tintMax
    const s = new Float32Array(20);
    writeStatic(s, 0, Array.from({ length: 16 }, () => 0), 0, 0, 1.14, 1, 0.5, 0, 2);
    expect(s[18]).toBe(packTint(1.14, 1, 0.5, 2));
  });
});

// The core replaces a merged mesh's `_draw`, relying on Babylon having bound effect, uniforms and geometry before it runs
// and on `_draw` issuing the draw through engine.drawElementsType (mesh.pure.js). Re-check on any Babylon upgrade.
describe('Babylon coupling pin', () => {
  it('is the version the multi-draw patch was written against', () => {
    expect(AbstractEngine.Version).toBe('9.26.2');
  });
  it('Mesh._draw exists and draws through engine.drawElementsType', () => {
    const draw = (Mesh.prototype as unknown as { _draw?: (...a: unknown[]) => unknown })._draw;
    expect(typeof draw).toBe('function');
    expect(String(draw)).toContain('drawElementsType');
  });
  it('drawElementsType applies the deferred render states first (the patched draw must call applyStates itself)', () => {
    const src = String((ThinEngine.prototype as unknown as { drawElementsType: unknown }).drawElementsType);
    expect(src).toContain('applyStates');
    expect(typeof (ThinEngine.prototype as unknown as { applyStates?: unknown }).applyStates).toBe('function');
    expect(typeof (ThinEngine.prototype as unknown as { _reportDrawCall?: unknown })._reportDrawCall).toBe('function');
  });
  it('the engine tracks its bound effect as _currentEffect (the patched draw binds per-mesh textures on it)', () => {
    expect(String((ThinEngine.prototype as unknown as { enableEffect: unknown }).enableEffect)).toContain('_currentEffect');
  });
});
