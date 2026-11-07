// D1 AC "walk sampler works on the new surface": the editor's walk sampler (TERRA's sampleGround, the same heights + diagonal
// bits as collision, D7) must agree with the C# collision sample on a STAMPED chunk at 10 000 points within 1 mm.
// The fixture is written by Mmorpg.Dyntr.Tests (StampTests.WalkSamplerFixture_IsWritten): run `dotnet test` first.
import { readFileSync, existsSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';
import { decodeChunk } from '@terra/bundle/chunk-codec';
import { sampleGround } from '@terra/stream/streamer';

const dir = fileURLToPath(new URL('../../generated/fixtures/', import.meta.url));

describe('walk sampler on a stamped chunk', () => {
  it('matches the collision surface within 1 mm', () => {
    const bin = `${dir}edited-chunk.bin`, json = `${dir}edited-chunk-samples.json`;
    expect(existsSync(bin), 'fixture missing: run dotnet test on Mmorpg.Dyntr.Tests first').toBe(true);
    const buf = readFileSync(bin);
    const c = decodeChunk(buf.buffer.slice(buf.byteOffset, buf.byteOffset + buf.byteLength));
    const samples = JSON.parse(readFileSync(json, 'utf8')) as [number, number, number][];
    expect(samples.length).toBe(10000);
    let worst = 0;
    for (const [lx, lz, y] of samples) {
      worst = Math.max(worst, Math.abs(sampleGround(c.heights, c.diagonal, c.cells, c.spacing, lx, lz) - y));
    }
    expect(worst).toBeLessThanOrEqual(0.001);
  });
});
