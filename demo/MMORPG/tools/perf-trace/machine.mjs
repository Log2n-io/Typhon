// Machine-level guards for perf-trace: an exclusive run lock shared by every session on this machine, and a pre-flight
// idle check so a contaminated run is visible in its own data.
import { execFileSync } from 'node:child_process';
import { closeSync, openSync, readFileSync, unlinkSync, writeSync } from 'node:fs';
import { cpus, tmpdir } from 'node:os';
import { join } from 'node:path';

export const LOCK_PATH = process.env.PERF_TRACE_LOCK ?? join(tmpdir(), 'mmorpg-perf.lock'); // env override: tests
const STALE_MS = 2 * 60 * 60 * 1000; // a run never legitimately holds the lock for 2 h

function alive(pid) {
  try {
    process.kill(pid, 0);
    return true;
  } catch (e) {
    return e.code === 'EPERM'; // exists, owned by someone else
  }
}

function readLock() {
  try {
    return JSON.parse(readFileSync(LOCK_PATH, 'utf8'));
  } catch {
    return null; // absent, or half-written: retried
  }
}

/**
 * Takes the machine-wide lock, waiting (polling every 5 s, printing who holds it) while another live run holds it.
 * A lock whose PID is dead or older than 2 h is stale and removed. Returns a release function (also run on exit).
 */
export async function acquireLock(label, log = (m) => console.error(m)) {
  let announced = false;
  for (;;) {
    try {
      const fd = openSync(LOCK_PATH, 'wx');
      writeSync(fd, JSON.stringify({ pid: process.pid, label, started: new Date().toISOString() }));
      closeSync(fd);
      break;
    } catch (e) {
      if (e.code !== 'EEXIST') {
        throw e;
      }
      const held = readLock();
      const age = held ? Date.now() - Date.parse(held.started) : 0;
      if (held && (!alive(held.pid) || age > STALE_MS)) {
        log(`perf-trace: removing stale lock (pid ${held.pid} '${held.label}', ${Math.round(age / 60000)} min)`);
        try {
          unlinkSync(LOCK_PATH);
        } catch {
          // someone else removed it first
        }
        continue;
      }
      if (!announced && held) {
        log(`perf-trace: waiting for the machine lock held by '${held.label}' (pid ${held.pid}) since ${held.started} …`);
        announced = true;
      }
      await new Promise((r) => setTimeout(r, 5000));
    }
  }
  let released = false;
  const release = () => {
    if (released) {
      return;
    }
    released = true;
    const held = readLock();
    if (held && held.pid === process.pid) {
      try {
        unlinkSync(LOCK_PATH);
      } catch {
        // already gone
      }
    }
  };
  process.on('exit', release);
  for (const sig of ['SIGINT', 'SIGTERM', 'SIGBREAK']) {
    process.on(sig, () => {
      release();
      process.exit(130);
    });
  }
  return release;
}

function cpuTimes() {
  let idle = 0;
  let total = 0;
  for (const c of cpus()) {
    idle += c.times.idle;
    total += c.times.user + c.times.nice + c.times.sys + c.times.irq + c.times.idle;
  }
  return { idle, total };
}

function gpuUtil() {
  try {
    const out = execFileSync('nvidia-smi', ['--query-gpu=utilization.gpu', '--format=csv,noheader,nounits'], { encoding: 'utf8', timeout: 5000 });
    const v = Number(out.trim().split(/\r?\n/)[0]);
    return Number.isFinite(v) ? v : null;
  } catch {
    return null; // no NVIDIA GPU / tool: reported as unknown
  }
}

/** Samples CPU and GPU utilisation for ~`ms`. `idle` is false above the thresholds (GPU % / CPU %). */
export async function preflight(ms = 2000, gpuMax = 10, cpuMax = 15) {
  const a = cpuTimes();
  const gpu = [];
  const steps = 4;
  for (let i = 0; i < steps; i++) {
    const g = gpuUtil();
    if (g !== null) {
      gpu.push(g);
    }
    await new Promise((r) => setTimeout(r, ms / steps));
  }
  const b = cpuTimes();
  const cpuPct = b.total > a.total ? +(100 * (1 - (b.idle - a.idle) / (b.total - a.total))).toFixed(1) : null;
  const gpuPct = gpu.length ? +(gpu.reduce((s, v) => s + v, 0) / gpu.length).toFixed(1) : null;
  const warnings = [];
  if (gpuPct !== null && gpuPct > gpuMax) {
    warnings.push(`GPU busy ${gpuPct} % (> ${gpuMax} %) before the run: another session or an open viewer tab is rendering`);
  }
  if (cpuPct !== null && cpuPct > cpuMax) {
    warnings.push(`CPU busy ${cpuPct} % (> ${cpuMax} %) before the run`);
  }
  return { sampledMs: ms, gpuPct, cpuPct, gpuSource: gpu.length ? 'nvidia-smi' : 'unavailable', idle: warnings.length === 0, warnings };
}
