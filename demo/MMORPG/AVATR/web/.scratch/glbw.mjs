import { chromium } from 'playwright-core';
const b = await chromium.launch({ headless: true });
const p = await b.newPage();
const glbs = [];
p.on('response', async (r) => { const u = r.url(); if (/\.glb(\?|$)/.test(u) || (r.headers()['content-type'] ?? '').includes('gltf-binary')) { try { glbs.push({ u, buf: await r.body() }); } catch {} } });
await p.goto('http://127.0.0.1:5331/?char=kk.adv.knight&custom=0&n=1&paused=1&inst=1');
await p.waitForFunction(() => window.__avatr?.ready === true, null, { timeout: 120000 });
await p.waitForTimeout(500);
await b.close();
const CT = { 5120: Int8Array, 5121: Uint8Array, 5122: Int16Array, 5123: Uint16Array, 5126: Float32Array };
const N = { SCALAR: 1, VEC2: 2, VEC3: 3, VEC4: 4 };
for (const { u, buf } of glbs) {
  const dv = new DataView(buf.buffer, buf.byteOffset, buf.byteLength);
  const jl = dv.getUint32(12, true);
  const j = JSON.parse(new TextDecoder().decode(buf.subarray(20, 20 + jl)));
  const bin = buf.subarray(20 + jl + 8);
  console.log(u.split('/').pop(), 'ext', JSON.stringify(j.extensionsUsed ?? []));
  const inf = [0, 0, 0, 0, 0];
  let tris = 0;
  for (const m of j.meshes ?? []) for (const pr of m.primitives) {
    const ai = pr.attributes.WEIGHTS_0;
    if (pr.indices !== undefined) tris += j.accessors[pr.indices].count / 3;
    if (ai === undefined) continue;
    const a = j.accessors[ai], bv = j.bufferViews[a.bufferView];
    const T = CT[a.componentType];
    const off = (bv.byteOffset ?? 0) + (a.byteOffset ?? 0);
    const stride = bv.byteStride ?? T.BYTES_PER_ELEMENT * 4;
    for (let i = 0; i < a.count; i++) {
      const v = new T(bin.buffer.slice(bin.byteOffset + off + i * stride, bin.byteOffset + off + i * stride + T.BYTES_PER_ELEMENT * 4));
      let k = 0; for (let c = 0; c < 4; c++) if (v[c] > (a.componentType === 5126 ? 1e-4 : 0)) k++;
      inf[k]++;
    }
  }
  console.log(u.split('/').slice(-2).join('/'), 'influences 0..4:', inf.join('/'), 'tris', tris);
}
