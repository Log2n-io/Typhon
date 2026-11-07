// Client of the TERRA dev host (README §5.1), reached through Vite's /api proxy.

/** Nested parameter object, snake_case as the host serialises WorldParams. Edited by dotted path (ParamField.path). */
export type ParamValue = number | boolean | string | ParamValue[] | { [k: string]: ParamValue };
export type WorldParams = { [k: string]: ParamValue };

export interface SurfaceInfo {
  id: number;
  name: string;
  color: string;
}

export interface WorldManifest {
  schema: number;
  generator_version: string;
  bundle_id: string;
  build: string;
  seed: string;
  params: WorldParams;
  size_m: number;
  spacing_m: number;
  cells_per_chunk: number;
  chunks_per_side: number;
  origin_m: number;
  sea_level_m: number;
  surfaces: SurfaceInfo[];
  stats: { stage: string; ms: number }[];
  rivers: { points: number[]; width: number[]; surface: number[]; end: string }[];
  lakes: { id: number; level: number; cells: number; max_depth: number }[];
  map_layers: string[];
  pois: { id: number; type: 'town' | 'fortress' | 'lair' | 'ruin'; x: number; z: number; radius: number; pad_height: number }[];
  roads: { points: number[]; height: number[]; bridge: boolean[]; from: number; to: number; spur: boolean }[];
  /** Town side lanes (layer 8b): drawn by the road ribbon layer at their own half width. */
  lanes?: { points: number[]; height: number[]; half: number; poi: number }[];
  /** Bridge decks (layer 8b): the road ribbon stops under them. */
  bridges?: { x: number; z: number; dx: number; dz: number; half_length: number; half_width: number }[];
  /** Building footprints (item 7): centre, yaw (sin, cos), rectangle in the building's frame. */
  footprints?: { x: number; z: number; sin: number; cos: number; min_x: number; min_z: number; max_x: number; max_z: number }[];
  zones: { id: number; name: string }[];
  /** placeholder-1 | catalogue-N: part of the bundle id. */
  prop_source: string;
  /** Global asset table: instances store the index. Footprint radius and height in metres at scale 1. */
  assets: { index: number; id: string; class: 'tree' | 'rock' | 'log' | 'bush' | 'waterplant' | 'flower' | 'mushroom' | 'grass'; footprint: number; height: number }[];
}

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

const KNOWN_MANIFEST_SCHEMA = 1;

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
  const m = (await r.json()) as WorldManifest;
  if (m.schema !== KNOWN_MANIFEST_SCHEMA) throw new Error(`world.json schema ${m.schema} is unknown`);
  return m;
}

/** `build` (WorldManifest.build) makes URLs change with the generator build, so the immutable HTTP cache stays correct. */
export function chunkUrl(bundleId: string, cx: number, cz: number, build: string): string {
  return `/api/bundles/${bundleId}/chunks/${cx}_${cz}.bin?b=${build}`;
}

export async function postPerf(run: unknown): Promise<void> {
  await fetch('/api/perf', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(run) });
}
