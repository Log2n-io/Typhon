// Babylon-free pieces of the prop layer: the worker and the unit tests import them.

/**
 * Floats per instance in the worker's packed prop array: local x, y, z, yaw (rad), scale, class, keep rank, asset, then
 * cos(yaw), sin(yaw) and the per-instance tint r, g, b, all derived in the worker so the main-thread rebuild does no trig
 * (window #6 follow-up: first sight of many chunks spiked 27–35 ms when this ran on the main thread).
 */
export const PROP_STRIDE = 13;

/**
 * Instance classes, index = the class byte (C# ScatterClass, flags bits 0–3; new classes are appended there). Every
 * per-class table in the prop layer has one entry per name (checked at construction); the golden chunk JSON carries C#'s
 * class count and a unit test pins this list against it.
 */
export const CLASS_NAMES = ['tree', 'rock', 'log', 'bush', 'waterplant', 'flower', 'mushroom', 'grass', 'tree_ancient', 'sapling', 'pebbles',
  'building', 'dressing'] as const;
export const CLASSES = CLASS_NAMES.length;

/**
 * Packs instances into PROP_STRIDE floats GROUPED BY CLASS (a counting sort, stable within a class), and returns the class
 * offsets: instances of class k are [start[k], start[k+1]) in instance units. The rebuild then skips whole classes whose
 * draw distance does not reach a chunk. An instance of an unknown class (≥ CLASSES: a C# class this client does not know
 * yet) is dropped and counted, never drawn with an undefined table entry (review 2026-11-07).
 */
export function packProps(instances: readonly { x: number; y: number; z: number; yaw: number; scale: number; flags: number; keepRank: number; asset: number }[]):
  { props: Float32Array; classStart: Uint32Array; dropped: number } {
  const counts = new Uint32Array(CLASSES);
  let dropped = 0;
  for (const q of instances) {
    const k = q.flags & 15;
    if (k < CLASSES) counts[k]!++;
    else dropped++;
  }
  const classStart = new Uint32Array(CLASSES + 1);
  for (let k = 0; k < CLASSES; k++) classStart[k + 1] = classStart[k]! + counts[k]!;
  const next = classStart.slice(0, CLASSES);
  const props = new Float32Array(classStart[CLASSES]! * PROP_STRIDE);
  for (const q of instances) {
    const k = q.flags & 15;
    if (k >= CLASSES) continue;
    const o = next[k]!++ * PROP_STRIDE;
    const yaw = (q.yaw / 65536) * Math.PI * 2, scale = q.scale / 4096; // ChunkCodec.ScaleOne
    props[o] = q.x;
    props[o + 1] = q.y;
    props[o + 2] = q.z;
    props[o + 3] = yaw;
    props[o + 4] = scale;
    props[o + 5] = k;
    props[o + 6] = q.keepRank;
    props[o + 7] = q.asset;
    props[o + 8] = Math.cos(yaw);
    props[o + 9] = Math.sin(yaw);
    instanceTint(yaw, scale, props, o + 10);
  }
  return { props, classStart, dropped };
}

/** A slight per-instance tone (brightness ±10 %, warm/cool ±4 %) from the instance's yaw and scale: render-only, deterministic. */
export function instanceTint(yaw: number, scale: number, out: Float32Array, o: number): void {
  const h1 = (Math.sin(yaw * 12.9898 + scale * 78.233) * 43758.5453) % 1, h2 = (Math.sin(yaw * 39.346 + 11.135) * 24634.6345) % 1;
  const br = 0.9 + 0.2 * Math.abs(h1), warm = 0.04 * h2;
  out[o] = br * (1 + warm);
  out[o + 1] = br;
  out[o + 2] = br * (1 - warm);
}

/**
 * Which levels draw an instance at distance d (reader rule: level k from errorM_k × perErr): the mesh level index, or −1,
 * and whether the impostor draws. Inside the impostor's fade band [sw, 1.15 sw] BOTH draw. Pure: unit-tested.
 */
export function selectLevels(d: number, meshErrorsM: readonly number[], impostorErrorM: number, perErr: number): { mesh: number; impostor: boolean } {
  const sw = impostorErrorM * perErr;
  const impostor = d >= sw;
  if (d >= sw * 1.15) return { mesh: -1, impostor };
  let mesh = 0;
  for (let i = 1; i < meshErrorsM.length; i++) if (meshErrorsM[i]! * perErr <= d) mesh = i;
  return { mesh, impostor };
}
