import { fileURLToPath } from 'node:url';
import { defineConfig } from 'vitest/config';

export default defineConfig({
  resolve: {
    alias: { '@terra': fileURLToPath(new URL('../../TERRA/web/src', import.meta.url)) },
    dedupe: ['@babylonjs/core', '@babylonjs/loaders', '@mmorpg/asset'],
  },
  test: { include: ['test/**/*.test.ts'] },
});
