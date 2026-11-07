// Dev host client (README §6.1). Types mirror dungeon.json (§4.1); unknown fields are ignored.

export interface DungeonParams {
  preset: string;
  theme: string;
  compactness: number;
  tiles: 'placeholder' | 'kit';
}

export interface ParamField {
  name: string;
  type: string;
  stage: string;
  default: unknown;
  options: string[];
  help: string;
  min: number;
  max: number;
  step: number;
}

export interface MarkerInfo {
  type: string;
  level: number;
  position: number[];
  yaw_quarter_turns: number;
  tier: number;
  key_id: number;
  room: number;
  extent: number[] | null;
}

export interface LightInfo {
  position: number[];
  radius: number;
  colour: number;
  level: number;
}

export interface ParamSchema {
  defaults: DungeonParams;
  fields: ParamField[];
}

export interface AssetInfo {
  index: number;
  id: string;
  rev: number;
  anchor: 'cell_centre' | 'edge_mid' | 'vertex';
  serves: string;
  covers: number;
  bounds: number[][];
  boxes: number[][][];
  anchor_offset: number[];
  /** "ceiling" for ceiling tiles (hidden when looking from above), absent otherwise. */
  layer?: string;
}

export interface RoomInfo {
  id: number;
  role: string;
  level: number;
  rows: number[][];
}

export interface DoorInfo {
  room_a: number;
  room_b: number;
  level: number;
  i: number;
  j: number;
  side: string;
  kind: string;
  lock_id: number;
}

export interface Manifest {
  schema: number;
  generator_version: string;
  bundle_id: string;
  seed: string;
  params: DungeonParams;
  catalogue_version: number;
  theme: string;
  frame: { cell_m: number; level_m: number; origin: number[] };
  graph: {
    levels: number;
    nodes: { id: number; role: string; level: number; depth: number; tier: number; key_id: number; parent: number }[];
    edges: { a: number; b: number; kind: 'open' | 'lock' | 'secret' | 'one_way'; lock_id: number; stair: boolean }[];
  };
  levels: { level: number; width: number; depth: number }[];
  rooms: RoomInfo[];
  doors: DoorInfo[];
  stairs?: { id: number; top_room: number; bottom_room: number; level_top: number; i: number; j: number; rise: 's' | 'e' | 'n' | 'w' }[];
  assets: AssetInfo[];
  markers: MarkerInfo[];
  lights: LightInfo[];
}

export interface CheckIssue {
  code: string;
  level: number;
  i: number;
  j: number;
  detail: string;
  /** 'grid': (i, j) is a cell / edge / vertex of `level`; 'graph': i is a node id (or a lock id for lock codes). */
  scope: 'grid' | 'graph';
}

export interface GenerateResponse {
  bundle_id: string;
  manifest: Manifest;
  checks: { issues: CheckIssue[]; gaps: { level: number; slot: string; i: number; j: number; reason: string }[] };
  stats: { total_ms: number; stages: { stage: string; ms: number }[]; pieces: number; layout: { attempts: number; density: number; loops_dropped: number } };
}

export const MANIFEST_SCHEMA = 1;

async function json<T>(r: Response): Promise<T> {
  if (!r.ok) throw new Error(`${r.url}: ${r.status} ${await r.text()}`);
  return (await r.json()) as T;
}

export async function fetchSchema(): Promise<ParamSchema> {
  return json<ParamSchema>(await fetch('/api/params/schema'));
}

export async function generate(seed: string, params: DungeonParams): Promise<GenerateResponse> {
  const r = await json<GenerateResponse>(
    await fetch('/api/generate', {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ seed, params }),
    }),
  );
  if (r.manifest.schema !== MANIFEST_SCHEMA) throw new Error(`dungeon.json schema ${r.manifest.schema} unknown`);
  return r;
}

export async function fetchBin(bundleId: string, file: 'tiles.bin' | 'walk.bin'): Promise<ArrayBuffer> {
  const r = await fetch(`/api/bundles/${bundleId}/${file}`);
  if (!r.ok) throw new Error(`${file}: ${r.status}`);
  return r.arrayBuffer();
}

export async function postPerf(run: unknown): Promise<void> {
  await fetch('/api/perf', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(run) });
}
