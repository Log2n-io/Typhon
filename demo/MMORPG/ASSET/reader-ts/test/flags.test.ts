import { describe, expect, it } from 'vitest';
import { NullEngine } from '@babylonjs/core/Engines/nullEngine';
import { LoadAssetContainerAsync } from '@babylonjs/core/Loading/sceneLoader';
import { Scene } from '@babylonjs/core/scene';
import { GLTFLoader } from '@babylonjs/loaders/glTF/2.0/glTFLoader';
import '@babylonjs/loaders/glTF/2.0';
import { FLAGS_KIND, registerFlagsExtension } from '../src/babylon';

/** A one-triangle GLB: POSITION (float) + _FLAGS (normalized u8 vec4). */
function flagsGlb(): Uint8Array {
  const pos = new Float32Array([0, 0, 0, 1, 0, 0, 0, 1, 0]);
  const flags = new Uint8Array([255, 0, 0, 255, 0, 128, 0, 255, 0, 0, 0, 51]);
  const bin = new Uint8Array(48);
  bin.set(new Uint8Array(pos.buffer), 0);
  bin.set(flags, 36);
  const json = {
    asset: { version: '2.0' },
    scene: 0,
    scenes: [{ nodes: [0] }],
    nodes: [{ mesh: 0, name: 'tri' }],
    meshes: [{ primitives: [{ attributes: { POSITION: 0, _FLAGS: 1 } }] }],
    buffers: [{ byteLength: 48 }],
    bufferViews: [
      { buffer: 0, byteOffset: 0, byteLength: 36 },
      { buffer: 0, byteOffset: 36, byteLength: 12 },
    ],
    accessors: [
      { bufferView: 0, componentType: 5126, count: 3, type: 'VEC3', min: [0, 0, 0], max: [1, 1, 0] },
      { bufferView: 1, componentType: 5121, normalized: true, count: 3, type: 'VEC4' },
    ],
  };
  let text = new TextEncoder().encode(JSON.stringify(json));
  const pad = (4 - (text.length % 4)) % 4;
  text = new Uint8Array([...text, ...new Array(pad).fill(0x20)]);
  const total = 12 + 8 + text.length + 8 + bin.length;
  const out = new Uint8Array(total);
  const dv = new DataView(out.buffer);
  dv.setUint32(0, 0x46546c67, true);
  dv.setUint32(4, 2, true);
  dv.setUint32(8, total, true);
  dv.setUint32(12, text.length, true);
  dv.setUint32(16, 0x4e4f534a, true);
  out.set(text, 20);
  dv.setUint32(20 + text.length, bin.length, true);
  dv.setUint32(24 + text.length, 0x004e4942, true);
  out.set(bin, 28 + text.length);
  return out;
}

describe('_FLAGS loader extension', () => {
  it('pins the private GLTFLoader methods the hook relies on (fails loudly on a Babylon upgrade)', () => {
    const proto = GLTFLoader.prototype as unknown as Record<string, unknown>;
    expect(typeof proto._loadVertexDataAsync).toBe('function');
    expect(typeof proto._loadVertexAccessorAsync).toBe('function');
  });

  it('loads _FLAGS as the flags vertex buffer, normalized u8 → floats in [0, 1], 4 per vertex', async () => {
    registerFlagsExtension();
    const engine = new NullEngine();
    const scene = new Scene(engine);
    scene.useRightHandedSystem = true;
    const container = await LoadAssetContainerAsync(flagsGlb(), scene, { pluginExtension: '.glb' });
    const mesh = container.meshes.find((m) => m.name === 'tri')!;
    const flags = mesh.getVerticesData(FLAGS_KIND)!;
    expect(flags).not.toBeNull();
    expect(flags.length).toBe(4 * mesh.getTotalVertices());
    expect(Array.from(flags).map((x) => Math.round(x * 255))).toEqual([255, 0, 0, 255, 0, 128, 0, 255, 0, 0, 0, 51]);
    expect(mesh.getVerticesData('position')!.length).toBe(9); // the default path still ran
    engine.dispose();
  });
});
