import { describe, expect, it } from 'vitest';
import { NullEngine } from '@babylonjs/core/Engines/nullEngine';
import { LoadAssetContainerAsync } from '@babylonjs/core/Loading/sceneLoader';
import { Scene } from '@babylonjs/core/scene';
import '@babylonjs/loaders/glTF/2.0';
import { hideSkinnedStandIns, lodLevels } from '../src/babylon';
import type { Descriptor } from '../src/catalogue';

/**
 * A character-shaped GLB (ASSET_FORMAT §6, revision 11): one joint, skinned mesh nodes under groups `lod0` (two parts,
 * one with two primitives) and `lod1` (one merged part, KHR_node_visibility hidden). Babylon moves skinned meshes out
 * of their groups, leaving same-name stand-ins: the case `hideSkinnedStandIns` and `lodLevels` handle.
 */
function characterGlb(): Uint8Array {
  const f32 = (a: number[]) => new Uint8Array(new Float32Array(a).buffer);
  const pos = f32([0, 0, 0, 1, 0, 0, 0, 1, 0]);
  const joints = new Uint8Array([0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
  const weights = f32([1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0]);
  const ibm = f32([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]);
  const parts = [pos, joints, weights, ibm];
  const offsets: number[] = [];
  let len = 0;
  for (const p of parts) { offsets.push(len); len += p.length; }
  const bin = new Uint8Array(len);
  parts.forEach((p, i) => bin.set(p, offsets[i]));
  const prim = { attributes: { POSITION: 0, JOINTS_0: 1, WEIGHTS_0: 2 } };
  const json = {
    asset: { version: '2.0' },
    extensionsUsed: ['KHR_node_visibility'],
    scene: 0,
    scenes: [{ nodes: [0, 1, 2, 3, 4, 5] }],
    nodes: [
      { name: 'root' },
      { name: 'Body', mesh: 0, skin: 0 },
      { name: 'Head', mesh: 1, skin: 0 },
      { name: 'lod1_Body', mesh: 0, skin: 0 },
      { name: 'lod0', children: [] as number[] },
      { name: 'lod1', extensions: { KHR_node_visibility: { visible: false } } },
    ],
    meshes: [{ primitives: [prim] }, { primitives: [prim, prim] }],
    skins: [{ joints: [0], inverseBindMatrices: 3 }],
    buffers: [{ byteLength: len }],
    bufferViews: parts.map((p, i) => ({ buffer: 0, byteOffset: offsets[i], byteLength: p.length })),
    accessors: [
      { bufferView: 0, componentType: 5126, count: 3, type: 'VEC3', min: [0, 0, 0], max: [1, 1, 0] },
      { bufferView: 1, componentType: 5121, count: 3, type: 'VEC4' },
      { bufferView: 2, componentType: 5126, count: 3, type: 'VEC4' },
      { bufferView: 3, componentType: 5126, count: 1, type: 'MAT4' },
    ],
  };
  // skinned mesh nodes as children of their LOD group (as the pipeline writes them)
  json.nodes[4]!.children = [1, 2];
  (json.nodes[5] as { children?: number[] }).children = [3];
  json.scenes[0]!.nodes = [0, 4, 5];
  let text = new TextEncoder().encode(JSON.stringify(json));
  text = new Uint8Array([...text, ...new Array((4 - (text.length % 4)) % 4).fill(0x20)]);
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

const descriptor = { render: { lods: [
  { node: 'lod0', triangles: 3, error_m: 0 },
  { node: 'lod1', triangles: 1, error_m: 0.1 },
] } } as unknown as Descriptor;

describe('skinned LOD levels (characters)', () => {
  it('Babylon leaves only stand-ins in the LOD groups (the premise of the fix)', async () => {
    const engine = new NullEngine();
    const scene = new Scene(engine);
    scene.useRightHandedSystem = true;
    const c = await LoadAssetContainerAsync(characterGlb(), scene, { pluginExtension: '.glb' });
    const lod1 = c.transformNodes.find((n) => n.name === 'lod1')!;
    expect(lod1.getChildMeshes(false).filter((m) => m.getTotalVertices() > 0)).toEqual([]);
    expect(c.meshes.find((m) => m.name === 'lod1_Body')!.isVisible).toBe(true); // KHR_node_visibility missed it
    engine.dispose();
  });

  it('hides the hidden levels\' meshes and finds each level\'s meshes by stand-in name', async () => {
    const engine = new NullEngine();
    const scene = new Scene(engine);
    scene.useRightHandedSystem = true;
    const c = await LoadAssetContainerAsync(characterGlb(), scene, { pluginExtension: '.glb' });
    hideSkinnedStandIns(c);
    const drawn = (names: string[]) => names.map((n) => c.meshes.find((m) => m.name === n)!.isVisible);
    expect(drawn(['lod1_Body'])).toEqual([false]);
    const levels = lodLevels(c, descriptor);
    const names = levels.map((l) => l.meshes.map((m) => m.name).sort());
    expect(names).toEqual([['Body', 'Head_primitive0', 'Head_primitive1'], ['lod1_Body']]);
    expect(levels[0]!.meshes.every((m) => m.isVisible)).toBe(true);
    engine.dispose();
  });
});
