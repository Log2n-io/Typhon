import { fileURLToPath } from 'node:url';
import { defineConfig } from 'vite';

// DYNTR editor (port 5332; 5331 was taken on this machine). The DYNTR host (5330) is proxied under /api.
// TERRA's web modules are imported read-only through @terra (mmo-main 2026-11-07: an alias, never a copy — a copy is a twin
// that drifts, R3/R4). Their bare imports (@babylonjs/*, @mmorpg/asset) must resolve to THIS app's node_modules: one Babylon.
const terra = fileURLToPath(new URL('../../TERRA/web/src', import.meta.url));
export default defineConfig({
  resolve: {
    alias: { '@terra': terra },
    dedupe: ['@babylonjs/core', '@babylonjs/loaders', '@mmorpg/asset'],
  },
  server: {
    host: '127.0.0.1',
    port: 5332,
    strictPort: true,
    fs: { allow: ['.', terra, '../../tools/perf-trace/browser', '../../ASSET/reader-ts'] },
    proxy: {
      '/api': { target: 'http://127.0.0.1:5330' },
    },
  },
  preview: { port: 5332, strictPort: true, proxy: { '/api': { target: 'http://127.0.0.1:5330' } } },
  worker: { format: 'es' },
  build: { target: 'es2022' },
});
