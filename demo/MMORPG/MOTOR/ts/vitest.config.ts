import { defineConfig } from 'vitest/config';

// Tests run from the package root (vite.config.ts roots the lab page at lab/).
export default defineConfig({ test: { root: '.', include: ['test/**/*.test.ts'] } });
