import { defineConfig } from 'vite';

// DUNGN viewer (port 5321). The dev host (5320) is proxied under /api so the page and its data share one origin.
export default defineConfig({
  server: {
    port: 5321,
    strictPort: true,
    // perf-trace's browser modules (GPU timer, GL state probe) and ASSET's reader live outside this root.
    fs: { allow: ['..', '../../tools/perf-trace/browser', '../../ASSET/reader-ts'] },
    proxy: {
      '/api': { target: 'http://127.0.0.1:5320' },
    },
  },
  // M5 gate runs serve the production build (no reload mid-run); IPv4 so perf-trace's 127.0.0.1 URL reaches it.
  preview: { port: 5321, strictPort: true, host: '127.0.0.1' },
  // One Babylon copy: the file: link to @mmorpg/asset would otherwise pull reader-ts's own (no glTF plugin there).
  resolve: { dedupe: ['@babylonjs/core', '@babylonjs/loaders'] },
  build: { target: 'es2022', assetsDir: 'static' }, // not assets/: that path is the asset-serve namespace
});
