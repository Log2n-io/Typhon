import { test } from 'node:test';
import assert from 'node:assert/strict';
import { linearFit, percentile, substitute } from '../lib.mjs';

test('percentile is nearest-rank on a sorted copy', () => {
  const xs = [5, 1, 4, 2, 3];
  assert.equal(percentile(xs, 0.5), 3);
  assert.equal(percentile(xs, 0.99), 5);
  assert.deepEqual(xs, [5, 1, 4, 2, 3]);
  assert.equal(percentile([], 0.5), null);
});

test('linearFit recovers slope and intercept (asymmetric data)', () => {
  const f = linearFit([1, 10, 50, 100].map((x) => ({ x, y: 0.4 + 0.03 * x })));
  assert.ok(Math.abs(f.slope - 0.03) < 1e-12);
  assert.ok(Math.abs(f.intercept - 0.4) < 1e-12);
  assert.ok(Math.abs(f.r2 - 1) < 1e-12);
  assert.equal(linearFit([{ x: 1, y: 2 }]), null);
  assert.equal(linearFit([{ x: 1, y: 2 }, { x: 1, y: 3 }]), null);
});

test('substitute keeps numbers numeric and quotes strings', () => {
  assert.equal(substitute('lab.setCount($v)', 50), 'lab.setCount(50)');
  assert.equal(substitute('set($v, $v)', '10'), 'set(10, 10)');
  assert.equal(substitute('mode($v)', 'vat'), 'mode("vat")');
});

import { gpuReliability, topAllocations } from '../lib.mjs';

test('gpuReliability flags the vsync-period cluster and accepts a clean series', () => {
  const clean = Array.from({ length: 100 }, (_, i) => 0.8 + (i % 10) * 0.02);
  assert.equal(gpuReliability(clean, 16.67).reliable, true);
  const bimodal = clean.map((v, i) => (i % 10 === 0 ? 16.4 : v));
  const r = gpuReliability(bimodal, 16.67);
  assert.equal(r.reliable, false);
  assert.match(r.reason, /bimodal/);
  assert.equal(gpuReliability(Array(50).fill(16.41), 16.67).reliable, false);
});

test('topAllocations aggregates self size by call site, largest first', () => {
  const frame = (fn, line) => ({ functionName: fn, url: 'http://x/a.js', lineNumber: line, columnNumber: 0 });
  const profile = { head: { callFrame: frame('(root)', 0), selfSize: 0, children: [
    { callFrame: frame('sample', 9), selfSize: 300, children: [{ callFrame: frame('alloc', 19), selfSize: 1000, children: [] }] },
    { callFrame: frame('alloc', 19), selfSize: 500, children: [] },
  ] } };
  const t = topAllocations(profile, 5, 2);
  assert.equal(t.sampledBytes, 1800);
  assert.equal(t.bytesPerSecond, 900);
  assert.equal(t.top[0].function, 'alloc');
  assert.equal(t.top[0].bytes, 1500);
  assert.equal(t.top[0].line, 20);
});

import { topSelfTime } from '../lib.mjs';

test('topSelfTime counts samples per function, skipping idle', () => {
  const cf = (n, l) => ({ functionName: n, url: 'u', lineNumber: l, columnNumber: 0 });
  const profile = {
    nodes: [{ id: 1, callFrame: cf('(root)', 0) }, { id: 2, callFrame: cf('render', 4) }, { id: 3, callFrame: cf('(idle)', 0) }, { id: 4, callFrame: cf('pose', 9) }],
    samples: [2, 2, 2, 4, 3, 3],
    startTime: 0,
    endTime: 6000,
  };
  const t = topSelfTime(profile, 5);
  assert.equal(t.top[0].function, 'render');
  assert.equal(t.top[0].samples, 3);
  assert.equal(t.top[0].selfMs, 3);
  assert.equal(t.busyShare, 0.667);
});

import { angleBackend, isSoftwareRenderer } from '../lib.mjs';

test('ANGLE backend per platform, overridable', () => {
  assert.equal(angleBackend('win32'), 'd3d11');
  assert.equal(angleBackend('darwin'), 'metal');
  assert.equal(angleBackend('linux'), 'default');
  assert.equal(angleBackend('darwin', 'gl'), 'gl');
});

test('software renderers are detected', () => {
  assert.equal(isSoftwareRenderer('ANGLE (Google, Vulkan 1.3.0 (SwiftShader Device (Subzero)), SwiftShader driver)'), true);
  assert.equal(isSoftwareRenderer('llvmpipe (LLVM 15.0.7, 256 bits)'), true);
  assert.equal(isSoftwareRenderer('ANGLE (NVIDIA, NVIDIA GeForce RTX 4070 Ti Direct3D11 vs_5_0 ps_5_0, D3D11)'), false);
  assert.equal(isSoftwareRenderer('ANGLE (Apple, ANGLE Metal Renderer: Apple M2, Unspecified Version)'), false);
});
