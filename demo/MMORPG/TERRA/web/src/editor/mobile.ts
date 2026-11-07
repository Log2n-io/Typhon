// Mobile editor (Loïc 2026-11-07): on a touch-first browser the UI collapses and navigation goes to touch controls.
//  - Detection: a coarse primary pointer and touch support; `?mobile=1` / `?mobile=0` forces it either way.
//  - Layout (style.css `body.mobile`): the parameter panel is a drawer behind a ☰ button; perf readout and 2D map behind toggles.
//  - Navigation: a left thumbstick moves (analog speed), a drag on the right 65 % looks, ▲ / ▼ climb and descend (fly),
//    a walk / fly toggle. Babylon's mouse-look input is removed so a touch on the stick never turns the camera.

import type { FlyCamera } from '../cameras/fly-camera';

export function isMobile(): boolean {
  const q = new URLSearchParams(location.search).get('mobile');
  if (q === '1') return true;
  if (q === '0') return false;
  return matchMedia('(pointer: coarse)').matches && navigator.maxTouchPoints > 0;
}

const STICK_R = 56; // px, thumbstick travel radius
const LOOK_RAD_PER_PX = 0.005;

function el<K extends keyof HTMLElementTagNameMap>(tag: K, cls: string, text = ''): HTMLElementTagNameMap[K] {
  const e = document.createElement(tag);
  e.className = cls;
  if (text) e.textContent = text;
  return e;
}

/** Turns the page into the mobile layout and wires the touch controls to the fly camera. */
export function setupMobile(fly: FlyCamera, canvas: HTMLCanvasElement): void {
  document.body.classList.add('mobile');
  fly.camera.inputs.removeByType('FreeCameraMouseInput');
  fly.camera.inputs.removeByType('FreeCameraTouchInput');
  canvas.style.touchAction = 'none';

  // --- toolbar: panel drawer, perf, map, walk/fly ---
  const bar = el('div', 'm-bar');
  const toggle = (label: string, target: () => Element | null, cls = 'open') => {
    const b = el('button', 'm-btn', label);
    b.onclick = () => {
      const t = target();
      if (!t) return;
      t.classList.toggle(cls);
      b.classList.toggle('on', t.classList.contains(cls));
    };
    bar.append(b);
    return b;
  };
  toggle('☰', () => document.getElementById('panel'));
  toggle('perf', () => document.getElementById('perf'));
  toggle('map', () => document.getElementById('map2d'));
  const walk = el('button', 'm-btn', 'walk');
  walk.onclick = () => {
    fly.walking = !fly.walking;
    fly.onModeChange(fly.walking);
  };
  const prev = fly.onModeChange;
  fly.onModeChange = (w) => {
    walk.textContent = w ? 'fly' : 'walk';
    up.style.display = down.style.display = w ? 'none' : '';
    prev(w);
  };
  bar.append(walk);
  document.body.append(bar);

  // --- left thumbstick: move ---
  const stick = el('div', 'm-stick');
  const knob = el('div', 'm-knob');
  stick.append(knob);
  document.body.append(stick);
  let stickId = -1, cx = 0, cy = 0;
  const setStick = (dx: number, dy: number) => {
    const d = Math.hypot(dx, dy), k = d > STICK_R ? STICK_R / d : 1;
    knob.style.transform = `translate(${dx * k}px, ${dy * k}px)`;
    fly.touchMove.x = (dx * k) / STICK_R; // right
    fly.touchMove.y = (-dy * k) / STICK_R; // forward
  };
  stick.addEventListener('pointerdown', (e) => {
    stickId = e.pointerId;
    const r = stick.getBoundingClientRect();
    cx = r.left + r.width / 2;
    cy = r.top + r.height / 2;
    stick.setPointerCapture(e.pointerId);
    setStick(e.clientX - cx, e.clientY - cy);
  });
  stick.addEventListener('pointermove', (e) => {
    if (e.pointerId === stickId) setStick(e.clientX - cx, e.clientY - cy);
  });
  const release = (e: PointerEvent) => {
    if (e.pointerId !== stickId) return;
    stickId = -1;
    setStick(0, 0);
  };
  stick.addEventListener('pointerup', release);
  stick.addEventListener('pointercancel', release);
  stick.addEventListener('lostpointercapture', release);

  // --- the right 65 % of the canvas: look ---
  let lookId = -1, lx = 0, ly = 0;
  canvas.addEventListener('pointerdown', (e) => {
    if (lookId !== -1 || e.clientX < innerWidth * 0.35) return;
    lookId = e.pointerId;
    lx = e.clientX;
    ly = e.clientY;
    canvas.setPointerCapture(e.pointerId);
  });
  canvas.addEventListener('pointermove', (e) => {
    if (e.pointerId !== lookId) return;
    const r = fly.camera.rotation;
    r.y += (e.clientX - lx) * LOOK_RAD_PER_PX;
    r.x = Math.max(-1.5, Math.min(1.5, r.x + (e.clientY - ly) * LOOK_RAD_PER_PX));
    lx = e.clientX;
    ly = e.clientY;
  });
  const endLook = (e: PointerEvent) => {
    if (e.pointerId === lookId) lookId = -1;
  };
  canvas.addEventListener('pointerup', endLook);
  canvas.addEventListener('pointercancel', endLook);
  canvas.addEventListener('lostpointercapture', endLook);

  // --- climb / descend (fly mode) ---
  // ▲ and ▼ counted separately: releasing one while the other is held keeps the other's climb (review 2026-11-07).
  const held = { up: false, down: false };
  const climb = () => (fly.touchMove.up = (held.up ? 1 : 0) - (held.down ? 1 : 0));
  const hold = (label: string, v: number) => {
    const b = el('button', 'm-btn m-hold', label);
    const key = v > 0 ? 'up' : 'down';
    const on = (e: Event) => {
      e.preventDefault();
      held[key] = true;
      climb();
    };
    const off = () => {
      held[key] = false;
      climb();
    };
    b.addEventListener('pointerdown', on);
    b.addEventListener('pointerup', off);
    b.addEventListener('pointercancel', off);
    b.addEventListener('pointerleave', off);
    return b;
  };
  const vert = el('div', 'm-vert');
  const up = hold('▲', 1);
  const down = hold('▼', -1);
  vert.append(up, down);
  document.body.append(vert);

  // Leaving the tab (or locking the screen) may not send pointercancel: every touch input is reset, so the camera never drifts
  // and a stale look pointer never blocks the next look (review 2026-11-07).
  const resetTouch = () => {
    stickId = -1;
    lookId = -1;
    setStick(0, 0);
    held.up = held.down = false;
    climb();
  };
  window.addEventListener('blur', resetTouch);
  document.addEventListener('visibilitychange', () => {
    if (document.hidden) resetTouch();
  });

  // Closing the drawer by tapping the scene keeps the view usable on a small screen.
  canvas.addEventListener('pointerdown', () => document.getElementById('panel')?.classList.remove('open'));
}
