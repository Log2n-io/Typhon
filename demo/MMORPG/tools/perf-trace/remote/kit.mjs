#!/usr/bin/env node
// perf-trace remote kit — measure on ANOTHER machine's browser over the LAN, with nothing installed there (README,
// "Remote kit"). This PC serves the built apps, `asset serve` and a runner page on ONE origin; the remote browser opens the
// runner URL, which loads each app in a same-origin iframe, drives it through the page contract (ready predicate, probe),
// samples frames per step and POSTs the results back here (remote-results/).
//
// Usage: node remote/kit.mjs [--plan] [remote/plans/weak-gpu.json] [--port 5399] [--host 0.0.0.0] [--no-build]
// (`npm run kit -- --plan x` under PowerShell drops `--plan`: the plan is also accepted as the one positional argument, and
// any other argument fails fast, so a run never silently falls back to the default plan.)
import { createServer, request } from 'node:http';
import { createReadStream, existsSync, mkdirSync, readFileSync, statSync, writeFileSync } from 'node:fs';
import { extname, join, normalize, resolve } from 'node:path';
import { networkInterfaces } from 'node:os';
import { spawnSync } from 'node:child_process';

const HERE = new URL('.', import.meta.url).pathname.replace(/^\/([A-Za-z]:)/, '$1');
const USAGE = 'usage: node remote/kit.mjs [--plan] <plan.json> [--port 5399] [--host 0.0.0.0] [--no-build]';
const VALUED = new Set(['--plan', '--port', '--host']);
const FLAGS = new Set(['--no-build']);
const optv = {};
const positional = [];
const argv = process.argv.slice(2);
for (let i = 0; i < argv.length; i++) {
  const a = argv[i];
  if (VALUED.has(a)) {
    if (i + 1 >= argv.length || argv[i + 1].startsWith('--')) {
      console.error(`${a} needs a value
${USAGE}`);
      process.exit(2);
    }
    optv[a.slice(2)] = argv[++i];
  } else if (FLAGS.has(a)) {
    optv[a.slice(2)] = true;
  } else if (a.startsWith('-')) {
    console.error(`unknown option ${a}
${USAGE}`);
    process.exit(2);
  } else {
    positional.push(a);
  }
}
if (positional.length > 1 || (positional.length === 1 && optv.plan !== undefined)) {
  console.error(`one plan only (got ${[optv.plan, ...positional].filter(Boolean).join(', ')})
${USAGE}`);
  process.exit(2);
}
const planPath = resolve(optv.plan ?? positional[0] ?? join(HERE, 'plans', 'weak-gpu.json'));
if (!existsSync(planPath)) {
  console.error(`no plan at ${planPath}
${USAGE}`);
  process.exit(2);
}
const port = Number(optv.port ?? 5399);
// LAN by default (the point of the kit); `--host 127.0.0.1` for a local dry run
const host = optv.host ?? '0.0.0.0';
const plan = JSON.parse(readFileSync(planPath, 'utf8'));
const planDir = resolve(planPath, '..');
console.log(`plan "${plan.label}" (${planPath}): ${plan.runs.length} runs, ${plan.runs.reduce((k, r) => k + r.steps.length, 0)} steps`);
const results = resolve(HERE, '..', 'remote-results');
mkdirSync(results, { recursive: true });

// 1. build every app with its base path (unless --no-build)
for (const [name, app] of Object.entries(plan.apps)) {
  app.distAbs = resolve(planDir, app.dist);
  if (!optv['no-build'] && app.build) {
    console.log(`building ${name}: ${app.build}`);
    const r = spawnSync(app.build, { cwd: resolve(planDir, app.cwd), shell: true, stdio: 'inherit' });
    if (r.status !== 0) {
      console.error(`build of ${name} failed`);
      process.exit(1);
    }
  }
  if (!existsSync(join(app.distAbs, 'index.html'))) {
    console.error(`${name}: no build at ${app.distAbs}`);
    process.exit(1);
  }
}

const TYPES = { '.html': 'text/html; charset=utf-8', '.js': 'text/javascript', '.mjs': 'text/javascript', '.css': 'text/css', '.json': 'application/json', '.wasm': 'application/wasm', '.png': 'image/png', '.svg': 'image/svg+xml', '.ktx2': 'image/ktx2', '.glb': 'model/gltf-binary', '.bin': 'application/octet-stream' };
// cross-origin isolation: performance.now() at full resolution (the apps time their own CPU work in microseconds)
const ISOLATION = { 'Cross-Origin-Opener-Policy': 'same-origin', 'Cross-Origin-Embedder-Policy': 'require-corp', 'Cross-Origin-Resource-Policy': 'same-origin' };

function sendFile(res, file) {
  const st = statSync(file);
  res.writeHead(200, { 'Content-Type': TYPES[extname(file)] ?? 'application/octet-stream', 'Content-Length': st.size, 'Cache-Control': 'no-store', ...ISOLATION });
  createReadStream(file).pipe(res);
}

const server = createServer((req, res) => {
  const url = new URL(req.url ?? '/', 'http://x');
  const path = decodeURIComponent(url.pathname);
  if (req.method === 'POST' && path === '/results') {
    let body = '';
    req.on('data', (c) => (body += c));
    req.on('end', () => {
      try {
        const data = JSON.parse(body);
        const tag = String(data.client?.label ?? 'remote').replace(/[^\w.-]+/g, '_');
        const file = join(results, `${new Date().toISOString().replace(/[:.]/g, '-')}-${tag}.json`);
        writeFileSync(file, JSON.stringify(data, null, 1));
        console.log(`results ← ${req.socket.remoteAddress}: ${file}`);
        res.writeHead(200, { 'Content-Type': 'application/json', ...ISOLATION });
        res.end(JSON.stringify({ saved: file }));
      } catch (e) {
        res.writeHead(400);
        res.end(String(e));
      }
    });
    return;
  }
  if (path === '/' || path === '/runner') {
    return sendFile(res, join(HERE, 'runner.html'));
  }
  if (path === '/plan.json') {
    res.writeHead(200, { 'Content-Type': 'application/json', 'Cache-Control': 'no-store', ...ISOLATION });
    return res.end(JSON.stringify({ label: plan.label, runs: plan.runs, apps: Object.fromEntries(Object.entries(plan.apps).map(([k, a]) => [k, { base: a.base, ready: a.ready, probe: a.probe }])) }));
  }
  // proxies (same origin for the apps): /assets → asset serve, /api → TERRA's host, … (plan.proxies)
  for (const px of plan.proxies ?? []) {
    if (path === px.prefix || path.startsWith(px.prefix + '/')) {
      const target = new URL(px.target);
      const upPath = px.strip ? req.url.slice(px.prefix.length) || '/' : req.url;
      const up = request({ host: target.hostname, port: target.port, method: req.method, path: upPath, headers: { ...req.headers, host: target.host } }, (r) => {
        res.writeHead(r.statusCode ?? 502, { ...r.headers, ...ISOLATION });
        r.pipe(res);
      });
      up.on('error', (e) => {
        res.writeHead(502);
        res.end(`${px.target} unreachable: ${e.message}`);
      });
      req.pipe(up);
      return;
    }
  }
  // /<app>/... → the app's build
  for (const app of Object.values(plan.apps)) {
    if (path.startsWith(app.base)) {
      const rel = path.slice(app.base.length) || 'index.html';
      const file = normalize(join(app.distAbs, rel));
      if (!file.startsWith(app.distAbs)) {
        res.writeHead(403);
        return res.end();
      }
      return existsSync(file) && statSync(file).isFile() ? sendFile(res, file) : sendFile(res, join(app.distAbs, 'index.html'));
    }
  }
  res.writeHead(404);
  res.end('not found');
});

server.listen(port, host, () => {
  const lan = host === '0.0.0.0' ? Object.values(networkInterfaces()).flat().filter((i) => i && i.family === 'IPv4' && !i.internal).map((i) => i.address) : [host];
  console.log(`\nremote kit "${plan.label}" ready. On the remote machine, open:`);
  for (const ip of lan) {
    console.log(`  http://${ip}:${port}/`);
  }
  console.log(`results are written to ${results}\n(Windows: allow inbound TCP ${port} in the firewall if the remote browser cannot connect.)`);
});
