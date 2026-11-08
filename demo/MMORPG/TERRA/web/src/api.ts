// Client of the TERRA dev host (README §5.1), reached through Vite's /api proxy. Editor only: the world view package reads
// bundles through bundle/manifest.ts and never calls /api/generate.

import { bundleChunkUrl, checkManifest, devBundleBase, type WorldManifest, type WorldParams } from './bundle/manifest';

export type { ParamValue, SurfaceInfo, WorldManifest, WorldParams } from './bundle/manifest';

export interface ParamField {
  layer: string;
  path: string;
  label: string;
  kind: 'choice' | 'number' | 'int' | 'bool';
  min: number;
  max: number;
  step: number;
  default: number;
  choices?: number[];
}

export interface ParamSchema {
  defaults: WorldParams;
  fields: ParamField[];
}

export async function fetchSchema(): Promise<ParamSchema> {
  const r = await fetch('/api/params/schema');
  if (!r.ok) throw new Error(`schema: HTTP ${r.status}`);
  return (await r.json()) as ParamSchema;
}

export async function generate(seed: string, params: WorldParams): Promise<WorldManifest> {
  const r = await fetch('/api/generate', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ seed, params }),
  });
  if (!r.ok) throw new Error(`generate: HTTP ${r.status} ${await r.text()}`);
  return checkManifest((await r.json()) as WorldManifest);
}

/** A chunk of a dev-host bundle (same layout as a static bundle, base /api/bundles/<id>). */
export function chunkUrl(bundleId: string, cx: number, cz: number, build: string): string {
  return bundleChunkUrl(devBundleBase(bundleId), cx, cz, build);
}

export async function postPerf(run: unknown): Promise<void> {
  await fetch('/api/perf', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(run) });
}
