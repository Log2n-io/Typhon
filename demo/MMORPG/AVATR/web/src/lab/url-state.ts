/**
 * Lab state in the URL (prototypes §1.5): a view can be shared and reproduced. Pure: parse/serialise only.
 */
export interface LabState {
  character: string;
  clip: string;
  speed: number;
  paused: boolean;
  /** Characters on stage (scaling series): actor 0 is the selected one, the others cycle through the catalogue. */
  count: number;
  /** Rotation-only retarget (README §4.5) on; off reproduces the raw clips (head pop "before" numbers). */
  retarget: boolean;
  /** Characters cast shadows. */
  shadows: boolean;
  /** Parts merged into one skinned mesh per character. */
  merge: boolean;
  /** Skin matrices written straight from the pose core (no joint-node writes, no Skeleton.prepare). */
  direct: boolean;
  /** Freeze what does not animate: world matrices, bounding sync, materials (near-path cost fix 2; needs direct). */
  freeze: boolean;
  /** Bench framing (Loïc): > 0 = orthographic camera sized so a character stands `px` pixels tall, grid fitted so all N
   * are inside the frustum. 0 = free orbit camera. */
  px: number;
  /** Instanced near/mid path (D21): templates + shared dynamic bone texture, one thin-instanced draw per mesh. */
  inst: boolean;
  /** Per-character customisation (seeded): uniform scale 0.85–1.15 and a colour tint (instanced path: instance data). */
  custom: boolean;
  /** Variety ladder: number of distinct models cycled over the N characters (0 = all the catalogue offers). */
  models: number;
  /** Weapons/shields in the handslots (skinned path; identity grip, verified by the M1 gallery). */
  weapons: boolean;
  /** M2 mixing scenario played by every character (empty = single clip per character, the M1 path). */
  scenario: string;
  /** LOD level loaded for every character (0 parts, 1 / 2 merged, ASSET rev 11). */
  lod: number;
  /** Per-instance mesh LOD (M3): the allowed error in pixels (t, D23); 0 = off, every character at `lod`. */
  lodT: number;
  /** Recording aid: every character gets an event-free twin beside it (same locomotion and aim). */
  twin: boolean;
  /** `debug`: flat colour per region instead of the texture; `proposal`: unpublished characters use public/region-proposals.json. */
  regions: string;
  /** Grip check: this one weapon prop replaces the character's kit, in the hand its `weapon` block names. */
  weapon: string;
  /** Socket check: the character carries a sheathed kit (back + hip) on its published sockets. */
  sheath: boolean;
  /** ArcRotate camera: alpha, beta, radius, target x, y, z. */
  cam: readonly [number, number, number, number, number, number] | null;
}

export const DEFAULT_STATE: LabState = {
  character: 'kk.adv.knight',
  clip: 'Idle_A',
  speed: 1,
  paused: false,
  count: 1,
  retarget: true,
  shadows: true,
  merge: false,
  direct: false,
  freeze: false,
  px: 0,
  inst: false,
  custom: false,
  models: 0,
  weapons: false,
  scenario: '',
  lod: 0,
  lodT: 0,
  twin: false,
  regions: '',
  weapon: '',
  sheath: false,
  cam: null,
};

function num(v: string | null, fallback: number): number {
  if (v === null || v === '') {
    return fallback;
  }
  const n = Number(v);
  return Number.isFinite(n) ? n : fallback;
}

export function parseState(search: string): LabState {
  const q = new URLSearchParams(search);
  let cam: LabState['cam'] = null;
  const c = q.get('cam');
  if (c !== null) {
    const parts = c.split(',').map(Number);
    if (parts.length === 6 && parts.every(Number.isFinite)) {
      cam = parts as unknown as LabState['cam'];
    }
  }
  return {
    character: q.get('char') ?? DEFAULT_STATE.character,
    clip: q.get('clip') ?? DEFAULT_STATE.clip,
    speed: num(q.get('speed'), DEFAULT_STATE.speed),
    paused: q.get('paused') === '1',
    count: Math.max(1, Math.min(4096, Math.floor(num(q.get('n'), DEFAULT_STATE.count)))),
    retarget: q.get('rt') !== '0',
    shadows: q.get('sh') !== '0',
    merge: q.get('merge') === '1',
    direct: q.get('direct') === '1',
    freeze: q.get('freeze') === '1',
    px: Math.max(0, num(q.get('px'), 0)),
    inst: q.get('inst') === '1',
    custom: q.get('custom') === '1',
    models: Math.max(0, Math.floor(num(q.get('models'), 0))),
    weapons: q.get('weapons') === '1',
    scenario: q.get('scenario') ?? '',
    lod: Math.max(0, Math.min(2, Math.floor(num(q.get('lod'), 0)))),
    lodT: Math.max(0, num(q.get('lodt'), 0)),
    twin: q.get('twin') === '1',
    regions: q.get('regions') ?? '',
    weapon: q.get('weapon') ?? '',
    sheath: q.get('sheath') === '1',
    cam,
  };
}

/** The parameters LabState owns; every other parameter of the page URL is an experiment flag and is kept as is. */
const OWNED = new Set(['char', 'clip', 'speed', 'paused', 'n', 'rt', 'sh', 'merge', 'direct', 'freeze', 'px', 'inst', 'custom', 'models', 'weapons', 'scenario', 'lod', 'lodt', 'twin', 'regions', 'weapon', 'sheath', 'cam']);

/**
 * The URL query of a state. `keep` (the current query) contributes every parameter LabState does not own: experiment flags
 * (`charrecv`, `shadowd`, `vat`, `street`…) must survive the rewrite, or a shared URL no longer reproduces the view (R5) and
 * flags read later see a different page (window #8 / #9: the grow path silently dropped `charrecv=0`).
 */
export function serializeState(s: LabState, keep = ''): string {
  const q = new URLSearchParams();
  for (const [k, v] of new URLSearchParams(keep)) {
    if (!OWNED.has(k)) {
      q.append(k, v);
    }
  }
  q.set('char', s.character);
  q.set('clip', s.clip);
  if (s.speed !== 1) {
    q.set('speed', String(s.speed));
  }
  if (s.paused) {
    q.set('paused', '1');
  }
  if (s.count !== 1) {
    q.set('n', String(s.count));
  }
  if (!s.retarget) {
    q.set('rt', '0');
  }
  if (!s.shadows) {
    q.set('sh', '0');
  }
  if (s.merge) {
    q.set('merge', '1');
  }
  if (s.direct) {
    q.set('direct', '1');
  }
  if (s.freeze) {
    q.set('freeze', '1');
  }
  if (s.px > 0) {
    q.set('px', String(s.px));
  }
  if (s.inst) {
    q.set('inst', '1');
  }
  if (s.custom) {
    q.set('custom', '1');
  }
  if (s.models > 0) {
    q.set('models', String(s.models));
  }
  if (s.weapons) {
    q.set('weapons', '1');
  }
  if (s.scenario) {
    q.set('scenario', s.scenario);
  }
  if (s.lod > 0) {
    q.set('lod', String(s.lod));
  }
  if (s.lodT > 0) {
    q.set('lodt', String(s.lodT));
  }
  if (s.twin) {
    q.set('twin', '1');
  }
  if (s.regions) {
    q.set('regions', s.regions);
  }
  if (s.weapon) {
    q.set('weapon', s.weapon);
  }
  if (s.sheath) {
    q.set('sheath', '1');
  }
  if (s.cam) {
    q.set('cam', s.cam.map((v) => +v.toFixed(3)).join(','));
  }
  return `?${q.toString()}`;
}
