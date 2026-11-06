// lod0 vs lod1 of one character through the reference reader path (viewer/chars.html ?solo=, orthographic, frozen frame 0).
// Usage: node viewer/scripts/lod-pair.cjs <playwright-core dir> <id> [extra query] [size px] [diff.png]
// Prints the covered pixels, the share differing > 8/255 and the mean signed luminance delta (lod1 - lod0).
const { chromium } = require(process.argv[2]);
const id = process.argv[3], extra = process.argv[4] || '', size = +(process.argv[5] || 600);
(async () => {
  const b = await chromium.launch({ headless: true, args: ['--use-angle=d3d11'] });
  const shots = {};
  for (const lvl of ['lod0', 'lod1']) {
    const p = await b.newPage({ viewport: { width: size, height: size } });
    await p.goto(`http://localhost:5301/chars.html?ids=${id}&solo=${lvl}${extra}`);
    await p.waitForFunction(() => window.__chars && window.__chars.ready, null, { timeout: 60000 });
    shots[lvl] = await p.evaluate(async () => {
      const sc = window.__scene; sc.animationGroups.forEach(g => { g.goToFrame(0); g.pause(); });
      document.getElementById('tags').innerHTML = '';
      await new Promise(r => setTimeout(r, 300)); sc.render();
      const c = document.getElementById('c'); const o = document.createElement('canvas'); o.width = c.width; o.height = c.height;
      const x = o.getContext('2d'); x.drawImage(c, 0, 0); return Array.from(x.getImageData(0, 0, o.width, o.height).data);
    });
    await p.close();
  }
  const A = shots.lod0, B = shots.lod1, bg = A.slice(0, 3);
  let cov = 0, diff = 0, both = 0, dl = 0;
  const isBg = (D, i) => Math.abs(D[i] - bg[0]) + Math.abs(D[i+1] - bg[1]) + Math.abs(D[i+2] - bg[2]) < 6;
  for (let i = 0; i < A.length; i += 4) {
    const a = !isBg(A, i), bb = !isBg(B, i);
    if (!a && !bb) continue;
    cov++;
    if (Math.max(Math.abs(A[i]-B[i]), Math.abs(A[i+1]-B[i+1]), Math.abs(A[i+2]-B[i+2])) > 8) diff++;
    if (a && bb) { both++; dl += (0.2126*(B[i]-A[i]) + 0.7152*(B[i+1]-A[i+1]) + 0.0722*(B[i+2]-A[i+2])); }
  }
  if (process.argv[6]) {
    const p2 = await b.newPage({ viewport: { width: size * 3, height: size } });
    await p2.setContent('<canvas id="o"></canvas>');
    await p2.evaluate(({ A, B, size }) => {
      const o = document.getElementById('o'); o.width = size * 3; o.height = size;
      const x = o.getContext('2d'); const img = x.createImageData(size * 3, size);
      for (let y = 0; y < size; y++) for (let xx = 0; xx < size; xx++) {
        const i = (y * size + xx) * 4;
        const put = (k, r, g, b2) => { const j = (y * size * 3 + xx + k * size) * 4; img.data.set([r, g, b2, 255], j); };
        put(0, A[i], A[i + 1], A[i + 2]); put(1, B[i], B[i + 1], B[i + 2]);
        const d = Math.max(Math.abs(A[i] - B[i]), Math.abs(A[i + 1] - B[i + 1]), Math.abs(A[i + 2] - B[i + 2]));
        put(2, d > 8 ? 230 : 245, d > 8 ? 30 : 245, d > 8 ? 30 : 245);
      }
      x.putImageData(img, 0, 0);
    }, { A, B, size });
    await p2.locator('#o').screenshot({ path: process.argv[6] });
  }
  console.log(JSON.stringify({ id, size, extra, pixels: cov, differ_gt8: +(diff / cov).toFixed(3), mean_lum_delta_lod1_minus_lod0: +(dl / both).toFixed(2) }));
  await b.close();
})();
