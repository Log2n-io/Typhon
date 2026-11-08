import { createReadStream, existsSync, readFileSync, statSync } from 'node:fs';
import { join, normalize, sep } from 'node:path';
import { fileURLToPath } from 'node:url';
import { defineConfig, type Plugin } from 'vite';

// Static baked bundles (bake-all output, gitignored) under /world/<dir>/: world.json, chunks/, map/. The game client's path,
// served here so the editor can open one with ?bundle=/world/<dir> (CLINT ask 2).
const BUNDLES = fileURLToPath(new URL('../generated/bundles', import.meta.url));
const TYPES: Record<string, string> = { '.json': 'application/json', '.bin': 'application/octet-stream' };

function staticBundles(): Plugin {
  return {
    name: 'terra-static-bundles',
    configureServer(server) {
      server.middlewares.use('/world', (req, res, next) => {
        const rel = decodeURIComponent((req.url ?? '/').split('?')[0]!);
        const file = normalize(join(BUNDLES, rel));
        if (!file.startsWith(BUNDLES + sep)) return next(); // no escape from the bundles directory
        try {
          if (!statSync(file).isFile()) return next();
        } catch {
          res.statusCode = 404;
          res.end();
          return;
        }
        res.setHeader('Content-Type', TYPES[file.slice(file.lastIndexOf('.'))] ?? 'application/octet-stream');
        createReadStream(file).pipe(res);
      });
    },
  };
}

// HTTPS for LAN devices (Loïc 2026-11-08: Android browsers force-upgrade to https): a self-signed certificate in .cert/
// (gitignored; openssl req -x509 … -addext "subjectAltName=IP:<lan ip>,IP:127.0.0.1,DNS:localhost"). Without it, plain http.
const CERT = fileURLToPath(new URL('./.cert/', import.meta.url));
const https = existsSync(CERT + 'cert.pem') && existsSync(CERT + 'key.pem')
  ? { cert: readFileSync(CERT + 'cert.pem'), key: readFileSync(CERT + 'key.pem') }
  : undefined;

// TERRA editor (port 5311). The dev host (5310) is proxied under /api so the page and its data share one origin.
export default defineConfig({
  plugins: [staticBundles()],
  // One Babylon copy: the ASSET reader is file-linked and would otherwise resolve its own (reader-ts README, Install).
  resolve: { dedupe: ['@babylonjs/core', '@babylonjs/loaders'] },
  server: {
    host: '0.0.0.0', // LAN access (Loïc 2026-11-07); open TCP 5311 in the Windows firewall
    port: 5311,
    strictPort: true,
    https,
    // The shared D17 GPU timer lives in tools/perf-trace/browser (imported, never copied).
    fs: { allow: ['.', '../../tools/perf-trace/browser', '../../ASSET/reader-ts'] },
    proxy: {
      '/api': { target: 'http://127.0.0.1:5310' },
      // Asset serve (5300) through the same origin, so a LAN client needs only 5311 (its 127.0.0.1 would be itself).
      '/asset-serve': { target: 'http://127.0.0.1:5300', rewrite: (p) => p.replace(/^\/asset-serve/, '') },
    },
  },
  preview: { port: 5311, strictPort: true },
  worker: { format: 'es' },
  build: { target: 'es2022' },
});
