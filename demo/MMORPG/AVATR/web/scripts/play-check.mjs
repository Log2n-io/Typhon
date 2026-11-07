// Play scene check (M4 AC: the play scene drives the whole vocabulary from the keyboard). Real key presses through the
// page: every vocabulary key must produce its event, the mixer must accept it, and the expected request must become active
// on its layer; locomotion and jump go through the throwaway mover (run up the 10° ramp to its 2 m plateau, jump = one
// start + one land). Writes ../../doc/design/AVATR/img/m4-play.png. Usage: node scripts/play-check.mjs [character]
import { chromium } from 'playwright-core';

const char = process.argv[2] ?? 'kk.adv.knight';
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11'] });
const p = await b.newPage({ viewport: { width: 1280, height: 720 } });
p.on('pageerror', (e) => console.log('pageerror', e.message.slice(0, 300)));
await p.goto(`http://127.0.0.1:5331/?play=1&n=1&char=${char}&custom=1`);
await p.waitForFunction('window.__avatr?.ready === true && window.__avatr.playState() !== null', null, { timeout: 240000 });
await p.click('canvas', { position: { x: 640, y: 360 } }); // focus
const st = () => p.evaluate(() => window.__avatr.playState());
const frames = (n) => p.evaluate((k) => new Promise((r) => { let i = 0; const f = () => (++i >= k ? r() : requestAnimationFrame(f)); requestAnimationFrame(f); }), n);
let fail = false;
const check = (ok, msg) => {
  console.log(`${ok ? 'ok  ' : 'FAIL'} ${msg}`);
  fail ||= !ok;
};

// screenshot at the start (facing the ramps and stairs), look-at / point-at target on
await p.keyboard.press('Digit0');
await frames(40);
await p.addStyleTag({ content: '#panel,#perf,#status{display:none!important}' });
await frames(5);
await p.screenshot({ path: '../../doc/design/AVATR/img/m4-play.png' });
await p.keyboard.press('Digit0');

// locomotion: run up the 10° ramp (lane z 0..4, the character starts at z = 2 facing +x)
await p.keyboard.down('ShiftLeft');
await p.keyboard.down('KeyW');
let maxY = 0;
// run until past the ramp onto the plateau (x > 4 + 11.34 + 1), whatever the character's measured run speed
for (let i = 0; i < 120; i++) {
  await frames(6);
  const s0 = await st();
  maxY = Math.max(maxY, s0.y);
  if (s0.x > 16.5) break;
}
await p.keyboard.up('KeyW');
await p.keyboard.up('ShiftLeft');
const after = await st();
check(maxY > 1.95 && maxY < 2.05, `run up the 10° ramp: max height ${maxY.toFixed(2)} m (plateau 2 m)`);
check(after.x > 8, `moved ${after.x.toFixed(1)} m along x`);
await frames(60);
// jump
await p.keyboard.down('Space');
await frames(3);
await p.keyboard.up('Space');
await frames(90);
const jl = (await st()).log.filter((e) => e.event === 'jump');
check(jl.length === 2 && jl[0].params.phase === 'start' && jl[1].params.phase === 'land' && jl.every((e) => e.accepted), `jump: ${jl.map((e) => e.params.phase).join(', ')}`);

// one key per event: [key, event, expected request, layer, hold frames before release (0 = tap)]
const KEYS = [
  ['Digit1', 'attack', 'attack', 'action'],
  ['Digit2', 'cast', 'cast', 'action'],
  ['Digit3', 'cast', 'channel', 'action', 40],
  ['Digit4', 'block', 'block', 'hold', 40],
  ['Digit5', 'cast', 'cast_raise', 'action'],
  ['Digit6', 'cast', 'cast_summon', 'action'],
  ['KeyI', 'hit', 'hit_light', 'react'],
  ['KeyJ', 'hit', 'hit_light', 'react'],
  ['KeyK', 'hit', 'hit_light', 'react'],
  ['KeyL', 'hit', 'hit_light', 'react'],
  ['Alt+KeyI', 'hit', 'hit_heavy', 'action'],
  ['KeyB', 'block_hit', 'block_hit', 'react'],
  ['KeyZ', 'dodge', 'dodge_left', 'base'],
  ['KeyX', 'dodge', 'dodge_back', 'base'],
  ['KeyC', 'dodge', 'dodge_right', 'base'],
  ['KeyV', 'dodge', 'dodge_front', 'base'],
  ['KeyF', 'interact', 'interact', 'action'],
  ['KeyU', 'use_item', 'use_item', 'action'],
  ['KeyG', 'pick_up', 'pick_up', 'action'],
  ['KeyT', 'throw', 'throw', 'action'],
  ['Digit7', 'emote', 'emote_wave', 'action'],
  ['Digit8', 'emote', 'emote_cheer', 'action'],
  ['Digit9', 'emote', 'emote_flex', 'action', 0, 'medium'], // Flexing exists on Large only: refused on Medium (no clip for this rig)
];
const rig = await p.evaluate(() => window.__avatr.sceneState?.().rig ?? null);
for (const [key, event, req, layer, hold, gapRig] of KEYS) {
  // let the previous request finish: a stronger running request rightly owns its slot (priority)
  for (let w = 0; w < 60; w++) {
    const l = (await st()).layers;
    if (!l.action.length && !l.base.length && !l.react.length && !l.hold.length) break;
    await frames(6);
  }
  const n0 = (await st()).log.length;
  if (hold) {
    await p.keyboard.down(key);
    await frames(8);
    const s1 = await st();
    await frames(hold);
    await p.keyboard.up(key);
    await frames(4);
    const s2 = await st();
    const e = s1.log.slice(n0).find((x) => x.event === event);
    const endEv = s2.log.slice(n0).find((x) => x.event === (event === 'cast' ? 'cast_end' : 'block_end'));
    check(!!e?.accepted && s1.layers[layer].includes(req) && !!endEv?.accepted, `${key} → ${event} → ${req} on ${layer}, released → ${endEv?.event}`);
  } else {
    await p.keyboard.press(key);
    await frames(6);
    const s1 = await st();
    const e = s1.log.slice(n0).find((x) => x.event === event);
    if (gapRig && !e?.accepted) {
      // a known rig gap: the event must be refused cleanly (nothing started) rather than play something else
      check(!!e && !s1.layers[layer].includes(req), `${key} → ${event}${' ' + JSON.stringify(e?.params)} refused: no clip on this rig (known gap on ${gapRig})`);
      continue;
    }
    check(!!e?.accepted && s1.layers[layer].includes(req), `${key} → ${event}${e ? ' ' + JSON.stringify(e.params) : ''} → ${req} on ${layer} (${s1.layers[layer].join(',')})`);
  }
}

// stances and combos: Tab cycles the stance; in 1h, presses chain the swings at the clips' cancel windows
await frames(60);
const stances = [];
for (let i = 0; i < 3; i++) {
  await p.keyboard.press('Tab');
  await frames(25);
  stances.push((await st()).stance);
}
check(stances.join(',') === 'unarmed,1h,2h', `Tab cycles stances: ${stances.join(', ')}`);
for (let i = 0; i < 8; i++) await p.keyboard.press('Tab'); // 2h → dual, bow, rifle, staff, shield, none, unarmed, 1h
await frames(10);
const s1h = (await st()).stance;
const seen = new Set();
await p.keyboard.press('Digit1');
for (let i = 0; i < 90; i++) {
  await frames(2);
  const s = await st();
  if (s.swing) seen.add(s.swing);
  if (i % 12 === 0) await p.keyboard.press('Digit1'); // mashing: one queued press per window
}
check(s1h === '1h' && seen.size >= 3, `1h combo by mashing: swings ${[...seen].join(' → ')}`);
for (let i = 0; i < 7; i++) await p.keyboard.press('Tab'); // 1h → 2h, dual, bow, rifle, staff, shield, none
await frames(30);
check((await st()).stance === null, 'stance back to none');

// root motion: a dodge moves the character by its published displacement, hips stay over the root
for (const [key, dir] of [['KeyX', 'back'], ['KeyZ', 'left']]) {
  await frames(60);
  const s0 = await st();
  await p.keyboard.press(key);
  let drift = 0;
  for (let i = 0; i < 40; i++) {
    await frames(2);
    const s = await st();
    drift = Math.max(drift, Math.hypot(s.hips[0] - s0.hips[0], s.hips[2] - s0.hips[2]));
  }
  const s1 = await st();
  const c = Math.cos(s0.yaw), sn = Math.sin(s0.yaw), dx = s1.x - s0.x, dz = s1.z - s0.z;
  const left = dx * c - dz * sn, fwd = dx * sn + dz * c;
  const along = dir === 'back' ? -fwd : left;
  check(along > 0.25 && drift < 0.03, `dodge ${dir}: travelled ${along.toFixed(2)} m (published displacement), hips drift ${(drift * 100).toFixed(1)} cm`);
}

// postures and tools: sequences (down → idle, stand → up), tool loop + tool_end, die + revive
const seq = async (key, expect, layer, wait) => {
  const n0 = (await st()).log.length;
  await p.keyboard.press(key);
  await frames(wait);
  const s = await st();
  const e = s.log.slice(n0)[0];
  check(!!e?.accepted && s.layers[layer].includes(expect), `${key} → ${e?.event}${e?.params?.kind ? ' ' + e.params.kind : ''} → ${expect} (${s.layers[layer].join(',')})`);
};
await frames(60);
await seq('KeyN', 'sit_chair_idle', 'base', 150);
await seq('Period', 'sit_chair_up', 'base', 10);
await frames(120);
await seq('KeyM', 'sit_floor_idle', 'base', 150);
await seq('Period', 'sit_floor_up', 'base', 10);
await frames(120);
await seq('Comma', 'lie_idle', 'base', 200);
await seq('Period', 'lie_up', 'base', 10);
await frames(150);
for (const tool of ['tool_chop', 'tool_dig', 'tool_hammer', 'tool_fish_idle', 'tool_saw', 'tool_pickaxe', 'tool_lockpick']) {
  await seq('KeyR', tool, 'base', tool === 'tool_fish_idle' ? 150 : 30);
  await seq('KeyY', tool, 'base', 1); // still fading on the frame after tool_end
  await frames(40);
}
await seq('KeyP', 'die', 'base', 30);
const locked = await (async () => { const n0 = (await st()).log.length; await p.keyboard.press('Digit1'); await frames(4); return (await st()).log.slice(n0)[0]; })();
check(locked && !locked.accepted, 'attack while dead is refused (death locks)');
await seq('KeyO', 'die', 'base', 1); // revive: death fading
await frames(60);
await b.close();
console.log(fail ? 'play-check FAILED' : 'play-check OK');
process.exit(fail ? 1 : 0);
