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
