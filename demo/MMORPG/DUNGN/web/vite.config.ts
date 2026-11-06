import { defineConfig } from 'vite';

// DUNGN viewer (port 5321). The dev host (5320) is proxied under /api so the page and its data share one origin.
export default defineConfig({
  server: {
    port: 5321,
    strictPort: true,
    proxy: {
      '/api': { target: 'http://127.0.0.1:5320' },
    },
  },
  preview: { port: 5321, strictPort: true },
  // One Babylon copy: the file: link to @mmorpg/asset would otherwise pull reader-ts's own (no glTF plugin there).
  resolve: { dedupe: ['@babylonjs/core', '@babylonjs/loaders'] },
  build: { target: 'es2022' },
});
