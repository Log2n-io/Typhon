// Parameter panel built from the host's schema (README §5.2): one collapsible section per layer, plus seed, view distance,
// regenerate. Parameters are nested (continent.land_fraction …) and edited by dotted path.

import type { ParamSchema, ParamValue, WorldParams } from '../api';

export interface PanelCallbacks {
  regenerate(seed: string, params: WorldParams): Promise<void>;
  viewDistance(m: number): void;
  timeOfDay(hours: number): void;
  /** Water shading detail 1–4. */
  waterDetail(level: number): void;
}

export function getPath(o: WorldParams, path: string): ParamValue | undefined {
  let cur: ParamValue | undefined = o;
  for (const k of path.split('.')) {
    if (cur === null || typeof cur !== 'object' || Array.isArray(cur)) return undefined;
    cur = (cur as { [k: string]: ParamValue })[k];
  }
  return cur;
}

export function setPath(o: WorldParams, path: string, v: ParamValue): void {
  const keys = path.split('.');
  let cur = o as { [k: string]: ParamValue };
  for (const k of keys.slice(0, -1)) {
    if (typeof cur[k] !== 'object' || cur[k] === null || Array.isArray(cur[k])) cur[k] = {};
    cur = cur[k] as { [k: string]: ParamValue };
  }
  cur[keys[keys.length - 1]!] = v;
}

/** Deep merge: `over` wins; objects merge, everything else replaces. */
export function mergeParams(base: WorldParams, over: WorldParams): WorldParams {
  const out: WorldParams = structuredClone(base);
  for (const [k, v] of Object.entries(over)) {
    const b = out[k];
    out[k] = v && typeof v === 'object' && !Array.isArray(v) && b && typeof b === 'object' && !Array.isArray(b)
      ? mergeParams(b as WorldParams, v as WorldParams)
      : v;
  }
  return out;
}

/** Parses a numeric field; null when not a finite number. Clamped to [min, max]; rounded for ints. */
export function clampField(raw: string, min: number, max: number, integer: boolean): number | null {
  if (raw.trim() === '') return null;
  const n = Number(raw);
  if (!Number.isFinite(n)) return null;
  const c = Math.min(max, Math.max(min, n));
  return integer ? Math.round(c) : c;
}

export function buildPanel(
  root: HTMLElement,
  schema: ParamSchema,
  seed: string,
  params: WorldParams,
  viewDistanceM: number,
  timeOfDay: number,
  cb: PanelCallbacks,
): void {
  root.replaceChildren();
  const h = (tag: string, text?: string) => {
    const e = document.createElement(tag);
    if (text) e.textContent = text;
    return e;
  };
  const row = (parent: HTMLElement, label: string, input: HTMLElement) => {
    const l = h('label');
    l.append(h('span', label), input);
    parent.append(l);
  };

  root.append(h('h3', 'TERRA'));
  const seedIn = document.createElement('input');
  seedIn.value = seed;
  seedIn.inputMode = 'numeric';
  row(root, 'Seed', seedIn);

  const values: WorldParams = structuredClone(params);
  const layers = [...new Set(schema.fields.map((f) => f.layer))];
  for (const layer of layers) {
    const det = document.createElement('details');
    det.open = layer === 'world';
    det.append(h('summary', layer));
    root.append(det);
    for (const f of schema.fields.filter((x) => x.layer === layer)) {
      const cur = getPath(values, f.path);
      if (f.kind === 'bool') {
        const cbx = document.createElement('input');
        cbx.type = 'checkbox';
        cbx.checked = cur === true;
        cbx.onchange = () => setPath(values, f.path, cbx.checked);
        row(det, f.label, cbx);
      } else if (f.kind === 'choice' && f.choices) {
        const sel = document.createElement('select');
        for (const c of f.choices) {
          const o = document.createElement('option');
          o.value = String(c);
          o.textContent = String(c);
          sel.append(o);
        }
        sel.value = String(cur);
        sel.onchange = () => setPath(values, f.path, Number(sel.value));
        row(det, f.label, sel);
      } else {
        const inp = document.createElement('input');
        inp.type = 'number';
        inp.min = String(f.min);
        inp.max = String(f.max);
        inp.step = f.kind === 'int' ? '1' : String(f.step || 'any');
        inp.value = String(cur);
        inp.onchange = () => {
          // Empty or invalid input restores the previous value; valid input is clamped to the schema range (review).
          const v = clampField(inp.value, f.min, f.max, f.kind === 'int');
          if (v === null) {
            inp.value = String(getPath(values, f.path));
            return;
          }
          inp.value = String(v);
          setPath(values, f.path, v);
        };
        row(det, f.label, inp);
      }
    }
  }

  const go = h('button', 'Regenerate') as HTMLButtonElement;
  go.onclick = async () => {
    const s = seedIn.value.trim();
    if (!/^\d{1,20}$/.test(s)) {
      seedIn.style.borderColor = 'red';
      return;
    }
    seedIn.style.borderColor = '';
    go.disabled = true; // one regenerate at a time (review); main.ts also drops stale responses
    try {
      await cb.regenerate(s, structuredClone(values));
    } finally {
      go.disabled = false;
    }
  };
  root.append(go);

  root.append(h('h3', 'View'));
  const vd = document.createElement('input');
  vd.type = 'range';
  vd.min = '256';
  vd.max = '8000';
  vd.step = '64';
  vd.value = String(viewDistanceM);
  const vdLabel = h('span', `${viewDistanceM} m`);
  vd.oninput = () => {
    vdLabel.textContent = `${vd.value} m`;
    cb.viewDistance(Number(vd.value));
  };
  row(root, 'Distance', vd);
  root.append(vdLabel);

  const tod = document.createElement('input');
  tod.type = 'range';
  tod.min = '0';
  tod.max = '24';
  tod.step = '0.1';
  tod.value = String(timeOfDay);
  const hhmm = (v: number) => {
    const m = Math.round(v * 60);
    return `${String(Math.floor(m / 60) % 24).padStart(2, '0')}:${String(m % 60).padStart(2, '0')}`;
  };
  const todLabel = h('span', hhmm(timeOfDay));
  tod.oninput = () => {
    todLabel.textContent = hhmm(Number(tod.value));
    cb.timeOfDay(Number(tod.value));
  };
  row(root, 'Time', tod);
  root.append(todLabel);

  const wd = document.createElement('input');
  wd.type = 'range';
  wd.min = '1';
  wd.max = '4';
  wd.step = '1';
  wd.value = '2';
  const wdLabel = h('span', wd.value);
  wd.oninput = () => {
    wdLabel.textContent = wd.value;
    cb.waterDetail(Number(wd.value));
  };
  row(root, 'Water detail', wd);
  root.append(wdLabel);

  const copy = h('button', 'Copy link') as HTMLButtonElement;
  copy.onclick = () => void navigator.clipboard.writeText(location.href);
  root.append(copy);
  root.append(h('div', 'WASD move · QE down/up · Shift faster · drag to look · G walk/fly · click map to teleport'));
}
