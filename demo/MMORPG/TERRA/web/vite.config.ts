import { defineConfig } from 'vite';

// TERRA editor (port 5311). The dev host (5310) is proxied under /api so the page and its data share one origin.
export default defineConfig({
  // One Babylon copy: the ASSET reader is file-linked and would otherwise resolve its own (reader-ts README, Install).
  resolve: { dedupe: ['@babylonjs/core', '@babylonjs/loaders'] },
  server: {
    host: '127.0.0.1',
    port: 5311,
    strictPort: true,
    // The shared D17 GPU timer lives in tools/perf-trace/browser (imported, never copied).
    fs: { allow: ['.', '../../tools/perf-trace/browser', '../../ASSET/reader-ts'] },
    proxy: {
      '/api': { target: 'http://127.0.0.1:5310' },
    },
  },
  preview: { port: 5311, strictPort: true },
  worker: { format: 'es' },
  build: { target: 'es2022' },
});
