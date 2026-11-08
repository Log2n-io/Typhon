// A world bundle as the renderer reads it (README §4): `<base>/world.json` + `<base>/chunks/<cx>_<cz>.bin`. One layout for
// the static bake-all output (dev server, CloudFront later) and the dev host (base = /api/bundles/<id>).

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
  assets: {
    index: number;
    id: string;
    class: 'tree' | 'rock' | 'log' | 'bush' | 'waterplant' | 'flower' | 'mushroom' | 'grass';
    footprint: number;
    height: number;
  }[];
}

export const KNOWN_MANIFEST_SCHEMA = 1;

/** Throws on a world.json this renderer cannot read. */
export function checkManifest(m: WorldManifest): WorldManifest {
  if (m.schema !== KNOWN_MANIFEST_SCHEMA) throw new Error(`world.json schema ${m.schema} is unknown`);
  return m;
}

/** `<base>` without a trailing slash. */
function trim(base: string): string {
  return base.endsWith('/') ? base.slice(0, -1) : base;
}

/** A caller-provided byte fetch (CLINT D26: every network read through its persistent store). */
export type FetchBytes = (url: string) => Promise<ArrayBuffer>;

/** Fetches and checks `<base>/world.json`, through `fetchBytes` when given. */
export async function loadManifest(base: string, fetchBytes?: FetchBytes): Promise<WorldManifest> {
  const url = `${trim(base)}/world.json`;
  let text: string;
  if (fetchBytes) {
    text = new TextDecoder().decode(await fetchBytes(url));
  } else {
    const r = await fetch(url);
    if (!r.ok) throw new Error(`world.json: HTTP ${r.status}`);
    text = await r.text();
  }
  return checkManifest(JSON.parse(text) as WorldManifest);
}

/**
 * `<base>/chunks/<cx>_<cz>.bin?b=<build>`. `build` (WorldManifest.build) makes URLs change with the generator build, so an
 * immutable HTTP cache stays correct.
 */
export function bundleChunkUrl(base: string, cx: number, cz: number, build: string): string {
  return `${trim(base)}/chunks/${cx}_${cz}.bin?b=${build}`;
}

/** The dev host's base for a bundle id. */
export function devBundleBase(bundleId: string): string {
  return `/api/bundles/${bundleId}`;
}
