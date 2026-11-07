import { defineConfig } from 'vitest/config';

// RENDR lab (R8, port 5351): `asset serve` (5300) proxied under /assets, as in the AVATR lab.
export default defineConfig({
  server: {
    port: 5351,
    strictPort: true,
    host: '127.0.0.1',
    fs: { allow: ['..', '../ASSET/reader-ts'] }, // setting allow replaces Vite's default
    proxy: {
      '/assets': { target: 'http://127.0.0.1:5300', rewrite: (p) => p.replace(/^\/assets/, '') },
    },
  },
  preview: { port: 5351, strictPort: true, host: '127.0.0.1' },
  // the ASSET reader (file: dependency) has its own @babylonjs as devDependencies: one Babylon only
  resolve: { dedupe: ['@babylonjs/core', '@babylonjs/loaders'] },
  build: { target: 'es2022', assetsDir: '_lab' },
  test: { include: ['test/**/*.test.ts'], environment: 'node' },
});
