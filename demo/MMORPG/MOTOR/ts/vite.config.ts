import { defineConfig } from 'vite';

// MOTOR lab (R8): `npm run lab` → http://127.0.0.1:5320/?world=kit. Serves the golden fixtures from ../golden.
export default defineConfig({
  root: 'lab',
  publicDir: false,
  server: {
    host: '127.0.0.1',
    port: 5320,
    strictPort: true,
    fs: { allow: ['..', '../../TERRA/web/src'] },
  },
  plugins: [
    {
      name: 'motor-golden',
      configureServer(server) {
        server.middlewares.use('/golden', async (req, res, next) => {
          const { readFile } = await import('node:fs/promises');
          const { join } = await import('node:path');
          try {
            const file = join(import.meta.dirname, '..', 'golden', decodeURIComponent((req.url ?? '').split('?')[0]!));
            const data = await readFile(file);
            res.setHeader('Content-Type', file.endsWith('.json') ? 'application/json' : 'application/octet-stream');
            res.end(data);
          } catch {
            next();
          }
        });
      },
    },
  ],
  build: { target: 'es2022' },
});
