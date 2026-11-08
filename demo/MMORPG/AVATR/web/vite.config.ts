import { defineConfig } from 'vitest/config';

// AVATR lab (port 5331). `asset serve` (5300) is proxied under /assets so page and assets share one origin (module map
// §7.1), which also lets the page be cross-origin isolated: COOP/COEP give performance.now() its fine resolution, needed
// to time the pose core in microseconds.
const isolation = {
  'Cross-Origin-Opener-Policy': 'same-origin',
  'Cross-Origin-Embedder-Policy': 'require-corp',
};

export default defineConfig({
  server: {
    port: 5331,
    strictPort: true,
    headers: isolation,
    // tools/perf-trace/browser/gpu-timer.ts lives outside this app's root.
    fs: { allow: ['..', '../../tools/perf-trace/browser', '../../ASSET/reader-ts', '../../RENDR'] }, // setting allow replaces Vite's default
    proxy: {
      '/assets': { target: 'http://127.0.0.1:5300', rewrite: (p) => p.replace(/^\/assets/, '') },
    },
  },
  preview: { port: 5331, strictPort: true, headers: isolation },
  // The reader (file: dependency) has its own node_modules/@babylonjs as devDependencies. Without dedupe it imports a
  // second Babylon whose SceneLoader has no glTF plugin registered ("No plugin or fallback for .glb").
  resolve: { dedupe: ['@babylonjs/core', '@babylonjs/loaders'] },
  // Build chunks under _lab/, not Vite's default assets/: /assets is the proxy to asset serve (collided in preview).
  // two pages: the lab (R8) and the character-layer page (layer.html, @mmorpg/avatr as CLINT drives it)
  build: { target: 'es2022', assetsDir: '_lab', rollupOptions: { input: { main: 'index.html', layer: 'layer.html' } } },
  test: { include: ['test/**/*.test.ts'], environment: 'node' },
});
