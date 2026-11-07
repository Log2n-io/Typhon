import { test } from 'node:test';
import assert from 'node:assert/strict';
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { tmpdir } from 'node:os';

process.env.PERF_TRACE_LOCK = join(tmpdir(), `perf-trace-test-${process.pid}.lock`);
const { acquireLock, LOCK_PATH } = await import('../machine.mjs');

test('lock: acquired, records pid/label, released', async () => {
  const release = await acquireLock('test-session', () => {});
  const held = JSON.parse(readFileSync(LOCK_PATH, 'utf8'));
  assert.equal(held.pid, process.pid);
  assert.equal(held.label, 'test-session');
  release();
  assert.equal(existsSync(LOCK_PATH), false);
});

test('lock: a dead holder is stale and taken over', async () => {
  writeFileSync(LOCK_PATH, JSON.stringify({ pid: 2 ** 22 + 12345, label: 'ghost', started: new Date().toISOString() }));
  const logs = [];
  const release = await acquireLock('me', (m) => logs.push(m));
  assert.match(logs[0], /stale lock/);
  assert.equal(JSON.parse(readFileSync(LOCK_PATH, 'utf8')).label, 'me');
  release();
});

const { attributeLoad } = await import('../machine.mjs');

test('preflight attribution excludes our own tree and decides idle on the external sum', () => {
  const rows = [
    { pid: 100, name: 'chrome', pct: 39 }, // the measuring browser: ours
    { pid: 7, name: 'msedge', pct: 0.8 },
    { pid: 4, name: 'System', pct: 1.7 },
  ];
  const r = attributeLoad(rows, new Set([50, 100]), 41, 3, 10, 15);
  assert.equal(r.gpuPct, 2.5);
  assert.equal(r.idle, true);
  assert.deepEqual(r.gpuTopExternal.map((x) => x.pid), [4, 7]);
  assert.equal(r.gpuTotalNvidiaSmi, 41);
});

test('preflight names the external culprit when not idle; falls back to the total without counters', () => {
  const r = attributeLoad([{ pid: 9, name: 'Blender', pct: 30 }], new Set([1]), 31, 2, 10, 15);
  assert.equal(r.idle, false);
  assert.match(r.warnings[0], /Blender#9 30 %/);
  const f = attributeLoad(null, new Set([1]), 26, 2, 10, 15);
  assert.equal(f.gpuPct, 26);
  assert.match(f.gpuSource, /nvidia-smi total/);
  assert.equal(f.idle, false);
});

const { parseTopIdle } = await import('../machine.mjs');

test('darwin CPU from the last top sample', () => {
  const text = 'CPU usage: 3.10% user, 5.20% sys, 91.70% idle\nSharedLibs: x\nCPU usage: 10.0% user, 6.0% sys, 84.0% idle\n';
  assert.equal(parseTopIdle(text), 16);
  assert.equal(parseTopIdle('garbage'), null);
});

const { profileFromCommandLine } = await import('../machine.mjs');
test('profileFromCommandLine names the --user-data-dir folder (quoted or not)', () => {
  assert.equal(profileFromCommandLine(String.raw`chrome.exe --type=gpu --user-data-dir="C:\Users\u\AppData\Local\ms-playwright\mcp-chrome-65906db" --foo`), 'mcp-chrome-65906db');
  assert.equal(profileFromCommandLine('/usr/bin/chrome --user-data-dir=/tmp/pw/profile-1/ --x'), 'profile-1');
  assert.equal(profileFromCommandLine('chrome --no-sandbox'), null);
});
