#!/usr/bin/env node
// Runs a kit plan in a local Chromium (Playwright) against a kit already serving on 127.0.0.1 — the same runner, steps and
// result file as a remote run, for measuring THIS machine in a perf window (D22).
// Usage: node remote/local-run.mjs [--port 5399] [--quick] [--width 1282 --height 985]
import { chromium } from 'playwright-core';

const argv = process.argv.slice(2);
const val = (n, d) => { const i = argv.indexOf(`--${n}`); return i >= 0 ? argv[i + 1] : d; };
for (let i = 0; i < argv.length; i++) {
  if (['--port', '--width', '--height'].includes(argv[i])) i++;
  else if (argv[i] !== '--quick') { console.error(`unknown argument ${argv[i]}\nusage: node remote/local-run.mjs [--port 5399] [--quick] [--width W --height H]`); process.exit(2); }
}
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11'] });
const p = await b.newPage({ viewport: { width: Number(val('width', 1282)), height: Number(val('height', 985)) } });
p.on('console', (m) => { if (m.type() === 'error') console.log('console:', m.text().slice(0, 200)); });
await p.goto(`http://127.0.0.1:${val('port', 5399)}/`);
await p.waitForFunction(() => !document.getElementById('go').disabled, null, { timeout: 30000 });
if (argv.includes('--quick')) await p.check('#quick');
await p.click('#go');
await p.waitForFunction(() => document.getElementById('state').textContent.startsWith('done'), null, { timeout: 1800000, polling: 1000 });
console.log(await p.evaluate(() => document.getElementById('log').textContent));
await b.close();
