import { defineConfig } from 'vite';

// Port 5301 (doc/design/0MAIN/prototypes.md §1). Assets come from `asset serve` on 5300; this page never reads a KayKit path.
export default defineConfig({
  resolve: { dedupe: ['@babylonjs/core', '@babylonjs/loaders'] }, // one Babylon copy (reader-ts README, Install)
  // tools/perf-trace/browser/gpu-timer.ts (shared D17 GPU timer) lives outside the ASSET workspace.
  server: { host: '127.0.0.1', port: 5301, strictPort: true, fs: { allow: ['..', '../../tools/perf-trace/browser'] } },
  preview: { host: '127.0.0.1', port: 5301, strictPort: true },
  build: { target: 'es2022' },
});
