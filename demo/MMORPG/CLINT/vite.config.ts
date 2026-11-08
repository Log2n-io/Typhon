import { createReadStream, statSync } from 'node:fs';
import { join, normalize, sep } from 'node:path';
import { fileURLToPath } from 'node:url';
import { defineConfig, type Plugin } from 'vite';

// Static baked bundles (TERRA bake-all output, gitignored) under /world/<dir>/: world.json, chunks/. The same layout as the
// CloudFront delivery later (module map §7.1).
const BUNDLES = fileURLToPath(new URL('../TERRA/generated/bundles', import.meta.url));
const TYPES: Record<string, string> = { '.json': 'application/json', '.bin': 'application/octet-stream' };

function staticBundles(): Plugin {
  return {
    name: 'clint-static-bundles',
    configureServer(server) {
      server.middlewares.use('/world', (req, res, next) => {
        const rel = decodeURIComponent((req.url ?? '/').split('?')[0]!);
        const file = normalize(join(BUNDLES, rel));
        if (!file.startsWith(BUNDLES + sep)) return next();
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

// The shard (default 5400; SHARD_PORT overrides, e.g. a private shard beside another session's).
const SHARD = Number(process.env.SHARD_PORT ?? 5400);

// CLINT dev server (5351). Asset serve (5300) is proxied so the page, the world and the assets share one origin.
export default defineConfig({
  plugins: [staticBundles()],
  // One copy of each: the file: packages carry their own node_modules (TERRA / AVATR integration notes).
  resolve: { dedupe: ['@babylonjs/core', '@babylonjs/loaders', '@mmorpg/rendr', '@mmorpg/asset'] },
  optimizeDeps: { exclude: ['@mmorpg/terra', '@mmorpg/avatr', '@mmorpg/motor', '@mmorpg/netwk', '@typhondb/client'] },
  server: {
    host: '0.0.0.0',
    port: 5351,
    strictPort: true,
    fs: { allow: ['.', '../TERRA/web', '../AVATR/web', '../RENDR', '../ASSET/reader-ts', '../MOTOR/ts', '../NETWK/ts', '../../../src/Typhon.Client.TypeScript', '../tools/perf-trace/browser'] },
    proxy: {
      '/asset-serve': { target: 'http://127.0.0.1:5300', rewrite: (p) => p.replace(/^\/asset-serve/, '') },
      // The shard (5400): login and WebSocket through the page origin (design §7.1: /auth and /ws go to the server).
      '/auth': { target: `http://127.0.0.1:${SHARD}` },
      '/ws': { target: `ws://127.0.0.1:${SHARD}`, ws: true },
      '/typhon': { target: `http://127.0.0.1:${SHARD}` },
    },
  },
  worker: { format: 'es' },
  build: { target: 'es2022' },
});
