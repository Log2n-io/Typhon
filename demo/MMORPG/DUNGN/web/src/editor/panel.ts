// Parameter panel, generated from GET /params/schema (README §6.1) so new parameters need no viewer change.

import type { DungeonParams, ParamSchema } from '../api';
import type { ViewName } from './url-state';

export interface PanelHandlers {
  regenerate(seed: string, params: DungeonParams): void;
  view(v: ViewName): void;
  level(l: number): void;
}

export interface Panel {
  setLevels(count: number, current: number): void;
  setView(v: ViewName): void;
  setChecks(text: string): void;
}

export function buildPanel(
  el: HTMLElement,
  schema: ParamSchema,
  seed: string,
  params: DungeonParams,
  view: ViewName,
  h: PanelHandlers,
): Panel {
  el.innerHTML = '';
  const title = document.createElement('h3');
  title.textContent = 'DUNGN';
  el.append(title);

  const seedInput = input('seed', seed);
  const dice = button('🎲', () => {
    seedInput.value = String(Math.floor(Math.random() * 2 ** 32));
    submit();
  });
  el.append(label('seed', seedInput), dice);

  const fields = new Map<string, HTMLInputElement | HTMLSelectElement>();
  let stage = '';
  for (const f of schema.fields) {
    if (f.stage !== stage) {
      stage = f.stage;
      const h3 = document.createElement('h3');
      h3.textContent = stage;
      el.append(h3);
    }
    const current = String((params as unknown as Record<string, unknown>)[f.name] ?? f.default);
    let ctl: HTMLInputElement | HTMLSelectElement;
    if (f.type === 'enum') {
      const sel = document.createElement('select');
      for (const o of f.options) {
        const opt = document.createElement('option');
        opt.value = opt.textContent = o;
        sel.append(opt);
      }
      sel.value = current;
      sel.addEventListener('change', submit);
      ctl = sel;
    } else if (f.type === 'number') {
      const i = input(f.name, current);
      i.type = 'range';
      i.min = String(f.min);
      i.max = String(f.max);
      i.step = String(f.step || 0.05);
      i.addEventListener('change', submit);
      ctl = i;
    } else {
      ctl = input(f.name, current);
    }
    ctl.title = f.help;
    fields.set(f.name, ctl);
    el.append(label(f.name, ctl));
  }

  el.append(button('regenerate', submit));

  const views = document.createElement('h3');
  views.textContent = 'view';
  el.append(views);
  const viewButtons = new Map<ViewName, HTMLButtonElement>();
  for (const v of ['graph', 'map', 'orbit', 'fp', 'tp'] as ViewName[]) {
    const b = button(v, () => h.view(v));
    viewButtons.set(v, b);
    el.append(b);
  }
  const levelSel = document.createElement('select');
  levelSel.addEventListener('change', () => h.level(Number(levelSel.value)));
  el.append(label('level', levelSel));

  const checks = document.createElement('div');
  checks.style.marginTop = '6px';
  checks.style.whiteSpace = 'pre-wrap';
  el.append(checks);

  function submit(): void {
    const p: Record<string, unknown> = {};
    for (const [name, ctl] of fields) {
      const f = schema.fields.find((x) => x.name === name)!;
      p[name] = f.type === 'number' ? Number(ctl.value) : ctl.value;
    }
    h.regenerate(seedInput.value.trim(), p as unknown as DungeonParams);
  }

  const panel: Panel = {
    setLevels(count, current) {
      levelSel.innerHTML = '';
      for (let k = 0; k < Math.max(1, count); k++) {
        const opt = document.createElement('option');
        opt.value = opt.textContent = String(k);
        levelSel.append(opt);
      }
      levelSel.value = String(Math.max(0, Math.min(current, count - 1)));
    },
    setView(v) {
      for (const [name, b] of viewButtons) b.classList.toggle('on', name === v);
    },
    setChecks(text) {
      checks.textContent = text;
    },
  };
  panel.setView(view);
  return panel;
}

function input(name: string, value: string): HTMLInputElement {
  const i = document.createElement('input');
  i.name = name;
  i.value = value;
  return i;
}

function label(text: string, ctl: HTMLElement): HTMLLabelElement {
  const l = document.createElement('label');
  l.append(text, ctl);
  return l;
}

function button(text: string, onClick: () => void): HTMLButtonElement {
  const b = document.createElement('button');
  b.textContent = text;
  b.addEventListener('click', onClick);
  return b;
}
