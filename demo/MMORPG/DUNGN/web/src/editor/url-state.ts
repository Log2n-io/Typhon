// URL = state (README §6.2): ?seed=…&p=<base64url params>&view=map|orbit&level=…&cam=alpha,beta,radius,tx,ty,tz

import type { DungeonParams } from '../api';

export type ViewName = 'graph' | 'map' | 'orbit' | 'fp' | 'tp';

const VIEWS: ViewName[] = ['graph', 'map', 'orbit', 'fp', 'tp'];

export interface OrbitCam {
  alpha: number;
  beta: number;
  radius: number;
  tx: number;
  ty: number;
  tz: number;
}

export interface UrlState {
  seed: string;
  params: Partial<DungeonParams>;
  view: ViewName;
  level: number;
  cam: OrbitCam | null;
  /** Point lights in the pool (README §3.5); null = default. */
  lights: number | null;
}

function b64urlEncode(s: string): string {
  return btoa(String.fromCharCode(...new TextEncoder().encode(s)))
    .replace(/\+/g, '-')
    .replace(/\//g, '_')
    .replace(/=+$/, '');
}

function b64urlDecode(s: string): string {
  const b = atob(s.replace(/-/g, '+').replace(/_/g, '/'));
  return new TextDecoder().decode(Uint8Array.from(b, (c) => c.charCodeAt(0)));
}

export function readUrlState(): UrlState {
  const q = new URLSearchParams(location.search);
  let params: Partial<DungeonParams> = {};
  const p = q.get('p');
  if (p) {
    try {
      params = JSON.parse(b64urlDecode(p)) as Partial<DungeonParams>;
    } catch {
      params = {};
    }
  }
  const camParts = q.get('cam')?.split(',').map(Number);
  const cam =
    camParts && camParts.length === 6 && camParts.every(Number.isFinite)
      ? { alpha: camParts[0]!, beta: camParts[1]!, radius: camParts[2]!, tx: camParts[3]!, ty: camParts[4]!, tz: camParts[5]! }
      : null;
  const seed = q.get('seed');
  return {
    seed: seed && /^\d+$/.test(seed) ? seed : '1',
    params,
    view: VIEWS.find((v) => v === q.get('view')) ?? 'map',
    level: Number(q.get('level') ?? 0) || 0,
    cam,
    lights: q.get('lights') !== null && Number.isFinite(Number(q.get('lights'))) ? Math.max(0, Math.floor(Number(q.get('lights')))) : null,
  };
}

export function writeUrlState(s: UrlState): void {
  // Start from the current query: flags this module does not own (merge, doors, lwr, walk, perfGpu, perfState) survive the
  // sync, so a reload keeps the same A/B arm.
  const q = new URLSearchParams(location.search);
  if (s.lights === null) q.delete('lights');
  if (!s.cam) q.delete('cam');
  q.set('seed', s.seed);
  q.set('p', b64urlEncode(JSON.stringify(s.params)));
  q.set('view', s.view);
  q.set('level', String(s.level));
  if (s.lights !== null) q.set('lights', String(s.lights));
  if (s.cam) {
    const c = s.cam;
    q.set('cam', [c.alpha, c.beta, c.radius, c.tx, c.ty, c.tz].map((v) => v.toFixed(3)).join(','));
  }
  const url = `${location.pathname}?${q.toString()}`;
  if (url !== `${location.pathname}${location.search}`) history.replaceState(null, '', url);
}
