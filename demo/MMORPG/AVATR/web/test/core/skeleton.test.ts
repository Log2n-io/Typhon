import { describe, expect, it } from 'vitest';
import { Path, bindClip, sampleClip, type Clip } from '../../src/core/clip';
import { Pose, jointSet } from '../../src/core/pose';
import { retargetClip, translationAudit, type RestMap } from '../../src/core/retarget';
import { topology, worldMatrices } from '../../src/core/skeleton';
import { facingCheck, validatePose } from '../../src/core/validate';

// A 4-joint chain with asymmetric offsets: hips (0, 1, 0) → chest (0, 0.5, 0) → head (0, 0.3, 0); arm off the chest at +X.
const joints = jointSet(['head', 'hips', 'chest', 'upperarm.l']); // order deliberately not parent-first
const parents: Record<string, string | null> = { hips: null, chest: 'hips', head: 'chest', 'upperarm.l': 'chest' };
const topo = topology(joints, (n) => parents[n] ?? null);

function restPose(headY: number): Pose {
  const p = new Pose(4);
  const set = (name: string, t: [number, number, number]): void => {
    p.t.set(t, (joints.index.get(name) ?? 0) * 3);
  };
  set('hips', [0, 1, 0]);
  set('chest', [0, 0.5, 0]);
  set('head', [0, headY, 0]);
  set('upperarm.l', [0.2, 0.4, 0]);
  return p;
}

function restMap(p: Pose): RestMap {
  return new Map(
    joints.names.map((n, i) => [
      n,
      { t: [p.t[i * 3] ?? 0, p.t[i * 3 + 1] ?? 0, p.t[i * 3 + 2] ?? 0], r: [0, 0, 0, 1], s: [1, 1, 1] } as const,
    ]),
  );
}

describe('topology + FK', () => {
  it('orders parents first and composes translations', () => {
    const order = [...topo.order];
    expect(order.indexOf(joints.index.get('hips') ?? -1)).toBeLessThan(order.indexOf(joints.index.get('head') ?? -1));
    const m = new Float32Array(4 * 16);
    worldMatrices(topo, restPose(0.3), m);
    const h = (joints.index.get('head') ?? 0) * 16;
    expect([m[h + 12], m[h + 13], m[h + 14]].map((v) => +(v ?? 0).toFixed(6))).toEqual([0, 1.8, 0]);
  });

  it('rotates children about their parent (90° about +Y moves the arm from +X to −Z)', () => {
    const p = restPose(0.3);
    const c = joints.index.get('chest') ?? 0;
    p.r.set([0, Math.SQRT1_2, 0, Math.SQRT1_2], c * 4);
    const m = new Float32Array(4 * 16);
    worldMatrices(topo, p, m);
    const a = (joints.index.get('upperarm.l') ?? 0) * 16;
    expect(m[a + 12]).toBeCloseTo(0);
    expect(m[a + 14]).toBeCloseTo(-0.2);
  });
});

describe('retarget + validation', () => {
  // The animset rests its head 0.115 m LOWER than the character (the Rig_Large case) and keys it every frame.
  const animsetRest = restPose(0.3);
  const characterRest = restPose(0.415);
  const clip: Clip = {
    name: 'nod',
    duration: 1,
    channels: [
      { joint: 'head', path: Path.Translation, times: new Float32Array([0, 1]), values: new Float32Array([0, 0.3, 0, 0, 0.3, 0]) },
      { joint: 'head', path: Path.Rotation, times: new Float32Array([0, 1]), values: new Float32Array([0, 0, 0, 1, 0.2, 0, 0, 0.98]) },
      { joint: 'hips', path: Path.Translation, times: new Float32Array([0, 1]), values: new Float32Array([0, 1, 0, 0, 0.9, 0]) },
      { joint: 'chest', path: Path.Scale, times: new Float32Array([0]), values: new Float32Array([1, 1, 1]) },
    ],
  };

  function headChest(c: Clip, t: number): number {
    const p = restPose(0.415);
    sampleClip(bindClip(c, joints), t, p);
    const m = new Float32Array(4 * 16);
    worldMatrices(topo, p, m);
    const h = (joints.index.get('head') ?? 0) * 16;
    const ch = (joints.index.get('chest') ?? 0) * 16;
    return Math.hypot((m[h + 12] ?? 0) - (m[ch + 12] ?? 0), (m[h + 13] ?? 0) - (m[ch + 13] ?? 0), (m[h + 14] ?? 0) - (m[ch + 14] ?? 0));
  }

  it('verbatim clip sinks the head by the rest difference (the head pop)', () => {
    expect(headChest(clip, 0.5)).toBeCloseTo(0.3, 6);
  });

  it('rotation-only retarget keeps the character head–chest distance and drops constant scale', () => {
    const r = retargetClip(clip, restMap(animsetRest), restMap(characterRest));
    expect(headChest(r, 0.5)).toBeCloseTo(0.415, 6);
    expect(r.channels.some((c) => c.path === Path.Scale)).toBe(false);
    expect(r.channels.filter((c) => c.path === Path.Translation).map((c) => c.joint)).toEqual(['hips']);
  });

  it('scales the hips translation by the rest ratio', () => {
    const tall = restPose(0.3);
    tall.t.set([0, 2, 0], (joints.index.get('hips') ?? 0) * 3);
    const r = retargetClip(clip, restMap(animsetRest), restMap(tall));
    const hips = r.channels.find((c) => c.joint === 'hips');
    expect(hips?.values[4]).toBeCloseTo(1.8); // 0.9 × (2 / 1)
  });

  it('keeps authored translation motion as a delta from the animset rest, scaled by the rig ratio', () => {
    const swing: Clip = {
      name: 'swing',
      duration: 1,
      channels: [
        { joint: 'upperarm.l', path: Path.Translation, times: new Float32Array([0, 1]), values: new Float32Array([0.2, 0.4, 0.1, 0.2, 0.4, -0.1]) },
      ],
    };
    const tall = restPose(0.3);
    tall.t.set([0, 2, 0], (joints.index.get('hips') ?? 0) * 3); // s = 2
    tall.t.set([0.5, 0.8, 0], (joints.index.get('upperarm.l') ?? 0) * 3);
    const r = retargetClip(swing, restMap(animsetRest), restMap(tall));
    const ch = r.channels[0];
    expect(ch?.joint).toBe('upperarm.l');
    expect([...(ch?.values ?? [])].map((v) => +v.toFixed(5))).toEqual([0.5, 0.8, 0.2, 0.5, 0.8, -0.2]);
  });

  it('audit lists the off-rest head translation', () => {
    const f = translationAudit([clip], restMap(characterRest));
    expect(f).toHaveLength(1);
    expect(f[0]?.joint).toBe('head');
    expect(f[0]?.offRest).toBeCloseTo(0.115, 6);
    expect(f[0]?.varies).toBeCloseTo(0, 6);
  });

  it('validatePose flags the verbatim pop as bone-length and passes the retargeted pose', () => {
    const rest = new Float32Array(4 * 16);
    worldMatrices(topo, characterRest, rest);
    const posed = new Float32Array(4 * 16);
    const verbatim = restPose(0.415);
    sampleClip(bindClip(clip, joints), 0.5, verbatim);
    worldMatrices(topo, verbatim, posed);
    expect(validatePose(topo, rest, posed).map((i) => `${i.kind}:${i.joint}`)).toEqual(['bone-length:head']);
    const fixed = restPose(0.415);
    sampleClip(bindClip(retargetClip(clip, restMap(animsetRest), restMap(characterRest)), joints), 0.5, fixed);
    worldMatrices(topo, fixed, posed);
    expect(validatePose(topo, rest, posed)).toEqual([]);
  });

  it('flags NaN and degenerate joints', () => {
    const rest = new Float32Array(4 * 16);
    worldMatrices(topo, characterRest, rest);
    const p = restPose(0.415);
    p.s.set([0, 0, 0], (joints.index.get('chest') ?? 0) * 3);
    p.t[0] = Number.NaN; // head
    const posed = new Float32Array(4 * 16);
    worldMatrices(topo, p, posed);
    const kinds = validatePose(topo, rest, posed).map((i) => `${i.kind}:${i.joint}`);
    expect(kinds).toContain('nan:head');
    expect(kinds).toContain('degenerate:chest');
  });

  it('facing: left arm at +X', () => {
    const rest = new Float32Array(4 * 16);
    worldMatrices(topo, characterRest, rest);
    expect(facingCheck(topo, rest).leftAtPlusX).toBe(false); // the fixture has no upperarm.r: reported, not passed
  });
});
