// URL = state (README §5.2): ?seed=…&p=<base64url params>&cam=x,y,z,pitch,yaw&vd=<m>&tod=<hours>. A view is shareable and reproducible.
// `p` holds only the parameters that differ from the defaults, so old links keep following new defaults (review). Query
// keys this module does not own (lwr, perfGpu, …) are kept on rewrite (review: they were silently dropped).

import type { ParamValue, WorldParams } from '../api';

export interface ViewState {
  seed: string;
  params: WorldParams;
  cam: { x: number; y: number; z: number; pitch: number; yaw: number } | null;
  viewDistanceM: number | null;
  /** Time of day in hours (item 4); null = the default. */
  timeOfDay?: number | null;
}

const OWNED = ['seed', 'p', 'cam', 'vd', 'tod'];

/** Pure: query → state. */
export function decodeState(q: URLSearchParams): ViewState {
  const rawSeed = q.get('seed') ?? '';
  const seed = /^\d{1,20}$/.test(rawSeed) ? rawSeed : '1';
  let params: WorldParams = {};
  const p = q.get('p');
  if (p) {
    try {
      const parsed: unknown = JSON.parse(fromBase64Url(p));
      if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) params = parsed as WorldParams;
    } catch {
      params = {};
    }
  }
  let cam: ViewState['cam'] = null;
  const c = (q.get('cam') ?? '').split(',').map(Number);
  if (c.length === 5 && c.every(Number.isFinite)) cam = { x: c[0]!, y: c[1]!, z: c[2]!, pitch: c[3]!, yaw: c[4]! };
  const vd = Number(q.get('vd'));
  const todRaw = q.get('tod');
  const tod = todRaw === null || todRaw === '' ? Number.NaN : Number(todRaw);
  return { seed, params, cam, viewDistanceM: Number.isFinite(vd) && vd > 0 ? vd : null,
    timeOfDay: Number.isFinite(tod) && tod >= 0 && tod <= 24 ? tod : null };
}

/** Pure: state → query, keeping every key of `base` this module does not own. */
export function encodeState(s: ViewState, defaults: WorldParams, base: URLSearchParams): URLSearchParams {
  const q = new URLSearchParams();
  base.forEach((v, k) => {
    if (!OWNED.includes(k)) q.set(k, v);
  });
  q.set('seed', s.seed);
  const diff = diffParams(s.params, defaults);
  if (Object.keys(diff).length > 0) q.set('p', toBase64Url(JSON.stringify(diff)));
  if (s.cam) {
    const c = s.cam;
    q.set('cam', [c.x.toFixed(1), c.y.toFixed(1), c.z.toFixed(1), c.pitch.toFixed(4), c.yaw.toFixed(4)].join(','));
  }
  if (s.viewDistanceM) q.set('vd', String(s.viewDistanceM));
  if (s.timeOfDay != null) q.set('tod', s.timeOfDay.toFixed(1));
  return q;
}

/** The leaves of `params` that differ from `defaults` (deep), as a sparse nested object. */
export function diffParams(params: WorldParams, defaults: WorldParams): WorldParams {
  const out: WorldParams = {};
  for (const [k, v] of Object.entries(params)) {
    const d = defaults[k];
    if (isObject(v) && isObject(d)) {
      const sub = diffParams(v as WorldParams, d as WorldParams);
      if (Object.keys(sub).length > 0) out[k] = sub;
    } else if (JSON.stringify(v) !== JSON.stringify(d)) {
      out[k] = v;
    }
  }
  return out;
}

export function readUrlState(): ViewState {
  return decodeState(new URLSearchParams(location.search));
}

export function writeUrlState(s: ViewState, defaults: WorldParams): void {
  const q = encodeState(s, defaults, new URLSearchParams(location.search));
  history.replaceState(null, '', `${location.pathname}?${q.toString()}`);
}

function isObject(v: ParamValue | undefined): boolean {
  return v !== null && typeof v === 'object' && !Array.isArray(v);
}

function toBase64Url(s: string): string {
  return btoa(s).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

function fromBase64Url(s: string): string {
  return atob(s.replace(/-/g, '+').replace(/_/g, '/'));
}
