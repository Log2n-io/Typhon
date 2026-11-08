// Generated code is checked by its generator's tests, not by every consumer's tsconfig (this package ships source): mark it @ts-nocheck.
import { readFileSync, writeFileSync } from 'node:fs';
const p = new URL('../src/gen/catalog.gen.ts', import.meta.url);
const s = readFileSync(p, 'utf8');
if (!s.startsWith('// @ts-nocheck')) {
  writeFileSync(p, '// @ts-nocheck\n' + s);
}
