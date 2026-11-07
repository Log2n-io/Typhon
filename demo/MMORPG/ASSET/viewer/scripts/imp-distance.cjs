// Impostor shimmer sheet (TERRA's distant-forest pointillism): a stand of one tree's impostor at 100 / 300 / 800 m
// with TERRA's camera (FOV 0.8, 720 px tall), 8 frames with sub-pixel camera jitter per distance.
// Prints the shimmer score per distance = mean over the stand's pixels of the per-pixel luminance standard deviation
// across the jittered frames (0-255; alpha-test aliasing raises it), and writes a sheet of upscaled crops.
// Usage: node viewer/scripts/imp-distance.cjs <playwright-core dir> <assets url> <id> <out.png> [label]
const { chromium } = require(process.argv[2]);
const [assets, id, out, label = ''] = process.argv.slice(3);
const W = 1280, H = 720, DISTS = [100, 300, 800], JITTER = 8;
(async () => {
  const b = await chromium.launch({ headless: true, args: ['--use-angle=d3d11'] });
  const crops = [], scores = [];
  for (const d of DISTS) {
    const p = await b.newPage({ viewport: { width: W, height: H } });
    await p.goto(`http://localhost:5301/imp-distance.html?assets=${encodeURIComponent(assets)}&id=${id}&dist=${d}`);
    await p.waitForFunction(() => window.__imp && window.__imp.ready === true, null, { timeout: 90000 });
    await p.waitForTimeout(500);
    const frames = await p.evaluate(async (n) => {
      const out = [];
      const c = document.getElementById('c');
      const o = document.createElement('canvas'); o.width = c.width; o.height = c.height;
      const x = o.getContext('2d');
      for (let k = 0; k < n; k++) {
        window.__imp.shot((k % 4) * 0.25, Math.floor(k / 4) * 0.25);
        await new Promise((r) => requestAnimationFrame(r));
        x.drawImage(c, 0, 0);
        out.push(Array.from(x.getImageData(0, 0, o.width, o.height).data));
      }
      return { w: o.width, h: o.height, frames: out };
    }, JITTER);
    const { w, h } = frames;
    const lum = (f, i) => 0.2126 * f[i] + 0.7152 * f[i + 1] + 0.0722 * f[i + 2];
    // the stand = pixels that differ from the sky/ground backdrop in ANY frame is hard to know; use the central window
    // the stand can reach: its width in pixels from the distance (49 m stand, FOV 0.8)
    const pxPerM = h / (2 * d * Math.tan(0.4));
    const half = Math.min(w / 2 - 1, Math.ceil(30 * pxPerM)), top = Math.max(0, Math.floor(h / 2 - 16 * pxPerM)), bot = Math.min(h - 1, Math.ceil(h / 2 + 6 * pxPerM));
    let sum = 0, n = 0;
    for (let y = top; y <= bot; y++) for (let x0 = w / 2 - half; x0 <= w / 2 + half; x0++) {
      const i = (y * w + Math.round(x0)) * 4;
      let m = 0; const v = frames.frames.map((f) => lum(f, i)); v.forEach((q) => { m += q; }); m /= v.length;
      let s = 0; v.forEach((q) => { s += (q - m) ** 2; });
      sum += Math.sqrt(s / v.length); n++;
    }
    scores.push(sum / Math.max(1, n));
    crops.push({ d, w, h, data: frames.frames[0], x0: Math.round(w / 2 - half), y0: top, cw: 2 * half + 1, ch: bot - top + 1 });
    await p.close();
  }
  console.log(`${id} ${label} shimmer (mean per-pixel luminance stddev under 1/4 px jitter): ` +
    DISTS.map((d, k) => `${d} m ${scores[k].toFixed(2)}`).join(' · '));
  const cell = 420;
  const p2 = await b.newPage({ viewport: { width: cell * crops.length, height: cell + 40 } });
  await p2.setContent('<canvas id="o"></canvas>');
  await p2.evaluate(({ crops, cell, scores, label, id }) => {
    const o = document.getElementById('o'); o.width = cell * crops.length; o.height = cell + 40;
    const x = o.getContext('2d'); x.fillStyle = '#fff'; x.fillRect(0, 0, o.width, o.height);
    x.imageSmoothingEnabled = false;
    for (const [k, c] of crops.entries()) {
      const src = document.createElement('canvas'); src.width = c.w; src.height = c.h;
      const sx = src.getContext('2d'); const img = sx.createImageData(c.w, c.h); img.data.set(c.data); sx.putImageData(img, 0, 0);
      const s = Math.min(cell / c.cw, cell / c.ch);
      x.drawImage(src, c.x0, c.y0, c.cw, c.ch, k * cell, 40, c.cw * s, c.ch * s);
      x.fillStyle = '#000'; x.font = '14px monospace';
      x.fillText(`${c.d} m  ×${s.toFixed(1)}  shimmer ${scores[k].toFixed(2)}`, k * cell + 6, 16);
    }
    x.fillText(`${id} ${label}`, 6, 34);
  }, { crops, cell, scores, label, id });
  await p2.screenshot({ path: out });
  await b.close();
})();
