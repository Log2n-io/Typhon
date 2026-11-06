import { describe, expect, it } from 'vitest';
import { AbstractEngine } from '@babylonjs/core/Engines/abstractEngine';
import { Mesh } from '@babylonjs/core/Meshes/mesh';
import { withDrawIdExtension } from '../../src/babylon/multidraw';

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

// The spike replaces a merged mesh's `_draw`, relying on Babylon having bound effect, uniforms and geometry before it
// runs and on `_draw` issuing the draw through engine.drawElementsType (mesh.pure.js). Re-check on any Babylon upgrade.
describe('Babylon coupling pin', () => {
  it('is the version the multi-draw patch was written against', () => {
    expect(AbstractEngine.Version).toBe('9.26.2');
  });
  it('Mesh._draw exists and draws through engine.drawElementsType', () => {
    const draw = (Mesh.prototype as unknown as { _draw?: (...a: unknown[]) => unknown })._draw;
    expect(typeof draw).toBe('function');
    expect(String(draw)).toContain('drawElementsType');
  });
});
