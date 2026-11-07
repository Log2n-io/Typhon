// DYNTR's own panel: stamp tool (D1) and wear simulation (D2/D3). Every open parameter of rnd-dynamic-terrain.md is live here.

import type { StampRules, StampTool } from './stamps';
import type { WearView } from './wear';

type Num = { label: string; min: number; max: number; step: number; get: () => number; set: (v: number) => void };

function el<K extends keyof HTMLElementTagNameMap>(tag: K, props: Partial<HTMLElementTagNameMap[K]> = {}, ...kids: (Node | string)[]): HTMLElementTagNameMap[K] {
  const e = Object.assign(document.createElement(tag), props);
  e.append(...kids);
  return e;
}

function slider(n: Num): HTMLElement {
  const out = el('span', { textContent: String(n.get()) });
  const input = el('input', { type: 'range', min: String(n.min), max: String(n.max), step: String(n.step), value: String(n.get()) });
  // The value shows while dragging; the setter (often a POST) runs once on release, not hundreds of times out of order.
  input.oninput = () => (out.textContent = input.value);
  input.onchange = () => n.set(Number(input.value));
  return el('label', {}, n.label, input, out);
}

function select(label: string, options: [string, string][], get: () => string, set: (v: string) => void): HTMLElement {
  const s = el('select');
  for (const [v, t] of options) s.append(el('option', { value: v, textContent: t, selected: v === get() }));
  s.onchange = () => set(s.value);
  return el('label', {}, label, s);
}

function check(label: string, get: () => boolean, set: (v: boolean) => void): HTMLElement {
  const c = el('input', { type: 'checkbox', checked: get() });
  c.onchange = () => set(c.checked);
  return el('label', {}, label, c);
}

export interface WearControls {
  profile: string;
  walkers: number;
  acceleration: number;
  scanRealS: number;
  focus: boolean;
  start: () => Promise<void>;
  apply: () => Promise<void>;
  pause: (p: boolean) => Promise<void>;
}

export function buildDyntrPanel(root: HTMLElement, stamps: StampTool, wear: WearView, wc: WearControls): { status: (s: string) => void; wearStats: (s: string) => void } {
  root.replaceChildren();
  const status = el('div', { className: 'dyntr-status' });
  const list = el('div');
  const renderList = () => {
    list.replaceChildren(...stamps.stamps.map((s) => {
      const move = el('button', { textContent: 'move', onclick: () => { stamps.moving = s.id; stamps.armed = true; status.textContent = `click to move stamp ${s.id}`; } });
      const del = el('button', { textContent: '✕', onclick: () => void stamps.remove(s.id) });
      return el('div', { className: 'dyntr-row' }, `#${s.id} r${s.half_xm}+${s.falloff_m} y${s.target_y.toFixed(1)}`, move, del);
    }));
  };
  // The panel owns the tool's status hook (a rebuilt panel replaces it: no chain to a detached one).
  stamps.onChange = (s) => {
    status.textContent = s;
    renderList();
  };

  const rules = (): StampRules => stamps.rules;
  const setRule = (patch: Partial<StampRules>) => void stamps.setRules({ ...rules(), ...patch });
  const wearStats = el('pre', { className: 'dyntr-stats' });

  root.append(
    el('h3', { textContent: 'Stamps (D1)' }),
    check('place on click (T)', () => stamps.armed, (v) => (stamps.armed = v)),
    slider({ label: 'radius m', min: 4, max: 120, step: 1, get: () => stamps.radiusM, set: (v) => (stamps.radiusM = v) }),
    slider({ label: 'falloff m', min: 2, max: 120, step: 1, get: () => stamps.falloffM, set: (v) => (stamps.falloffM = v) }),
    slider({ label: 'lift m', min: -6, max: 6, step: 0.25, get: () => stamps.liftM, set: (v) => (stamps.liftM = v) }),
    select('surface', [['0', 'keep'], ['16', 'town ground'], ['15', 'road'], ['17', 'farmland']], () => String(stamps.surfaceId), (v) => (stamps.surfaceId = Number(v))),
    el('h3', { textContent: 'Rules' }),
    slider({ label: 'max Δy m', min: 1, max: 20, step: 0.5, get: () => rules().max_delta_m, set: (v) => setRule({ max_delta_m: v }) }),
    slider({ label: 'max slope °', min: 10, max: 60, step: 1, get: () => rules().max_slope_deg, set: (v) => setRule({ max_slope_deg: v }) }),
    select('water', [['0', 'clamp (+margin)'], ['1', 'forbidden']], () => String(rules().water), (v) => setRule({ water: Number(v) })),
    select('roads', [['0', 'road beds win'], ['1', 'stamp absorbs']], () => String(rules().roads), (v) => setRule({ roads: Number(v) })),
    list,
    status,
    el('h3', { textContent: 'Wear (D2/D3)' }),
    select('profile', [['demo', 'demo (10–15 min / 1–2 h)'], ['live', 'live (2–3 h / 3–7 d)']], () => wc.profile, (v) => { wc.profile = v; void wc.apply(); }),
    slider({ label: 'walkers', min: 0, max: 4096, step: 1, get: () => wc.walkers, set: (v) => { wc.walkers = v; void wc.apply(); } }),
    slider({ label: 'time ×', min: 1, max: 10000, step: 1, get: () => wc.acceleration, set: (v) => { wc.acceleration = v; void wc.apply(); } }),
    check('walkers near camera only', () => wc.focus, (v) => { wc.focus = v; void wc.apply(); }),
    check('wear overlay', () => wear.enabled, (v) => { wear.enabled = v; wear.reset(); }),
    check('grass thinning', () => wear.thinning, (v) => { wear.thinning = v; wear.applyThinning(); }),
    el('button', { textContent: 'start / restart wear', onclick: () => void wc.start() }),
    el('button', { textContent: 'pause', onclick: () => void wc.pause(true) }),
    el('button', { textContent: 'resume', onclick: () => void wc.pause(false) }),
    wearStats,
  );
  renderList();
  return { status: (s) => (status.textContent = s), wearStats: (s) => (wearStats.textContent = s) };
}
