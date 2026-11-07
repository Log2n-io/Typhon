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

/**
 * Per-process GPU utilisation on Windows from the `\GPU Engine(*)\Utilization Percentage` counters (instance names carry
 * `pid_<n>` and `engtype_<kind>`), averaged over `samples` 1 s samples. Per process: the max over its engine types (an
 * engine is a separate queue; summing 3D + Copy would double-count a frame). Null when the counters are unavailable.
 */
function gpuPerProcess(samples) {
  if (process.platform !== 'win32') {
    return null;
  }
  const ps = `
$ErrorActionPreference = 'Stop'
$s = Get-Counter '\\GPU Engine(*)\\Utilization Percentage' -SampleInterval 1 -MaxSamples ${samples} -ErrorAction SilentlyContinue
# A GPU engine instance can vanish mid-sample (a process exits): Get-Counter then reports "data in one of the performance
# counter samples is not valid" (AVATR window #5). Keep the valid samples instead of failing the pre-flight.
$acc = @{}
foreach ($c in $s.CounterSamples) {
  if ($c.Status -ne 0) { continue }
  if ($c.InstanceName -match 'pid_(\\d+)_.*engtype_(\\w+)') {
    $k = "$($Matches[1])|$($Matches[2])"
    if (-not $acc.ContainsKey($k)) { $acc[$k] = 0.0 }
    $acc[$k] += $c.CookedValue
  }
}
$out = @{}
foreach ($k in $acc.Keys) {
  $p, $e = $k.Split('|')
  $v = $acc[$k] / ${samples}
  if (-not $out.ContainsKey($p) -or $out[$p] -lt $v) { $out[$p] = $v }
}
$res = foreach ($p in $out.Keys) {
  $name = (Get-Process -Id ([int]$p) -ErrorAction SilentlyContinue).ProcessName
  [pscustomobject]@{ pid = [int]$p; name = $name; pct = [math]::Round($out[$p], 2) }
}
@($res) | ConvertTo-Json -Compress
`;
  try {
    const out = execFileSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', ps], { encoding: 'utf8', timeout: 20000 });
    const rows = JSON.parse(out.trim() || '[]');
    return (Array.isArray(rows) ? rows : [rows]).filter((r) => r && Number.isFinite(r.pct));
  } catch {
    return null;
  }
}

/** PIDs of this process and its descendants (Windows: Win32_Process parent links), to exclude from attribution. */
function ownPids() {
  const own = new Set([process.pid]);
  if (process.platform !== 'win32') {
    return own;
  }
  try {
    const out = execFileSync(
      'powershell.exe',
      ['-NoProfile', '-NonInteractive', '-Command', 'Get-CimInstance Win32_Process | Select-Object ProcessId,ParentProcessId | ConvertTo-Json -Compress'],
      { encoding: 'utf8', timeout: 20000 },
    );
    const procs = JSON.parse(out);
    let grew = true;
    while (grew) {
      grew = false;
      for (const p of procs) {
        if (own.has(p.ParentProcessId) && !own.has(p.ProcessId)) {
          own.add(p.ProcessId);
          grew = true;
        }
      }
    }
  } catch {
    // attribution then simply includes our children, which the pre-flight has none of when it runs before any pass
  }
  return own;
}

/**
 * Samples CPU (OS counters) and GPU for ~2 s. GPU is attributed per process where the OS allows it (Windows engine
 * counters); the tool's own process tree is excluded, the top 5 external consumers are recorded, and `idle` is decided
 * on the EXTERNAL sum (mmo-main 2026-11-06: a raw nvidia-smi total had counted the measuring Chrome of the previous
 * pass as "another session"). nvidia-smi stays as the reported total.
 */
export async function preflight(ms = 2000, gpuMax = 10, cpuMax = 15) {
  const a = cpuTimes();
  const total = gpuUtil();
  const perProcess = gpuPerProcess(Math.max(2, Math.round(ms / 1000)));
  if (perProcess) {
    // name the browser profile of the top consumers, so a session's forgotten automation browser has an obvious owner
    // (window #5: chrome#48084 was a Playwright-MCP Chrome, profile mcp-chrome-65906db)
    for (const r of perProcess.filter((x) => x.pct > 1).sort((x, y) => y.pct - x.pct).slice(0, 3)) {
      r.profile = browserProfile(r.pid);
    }
  }
  const b = cpuTimes();
  // macOS: os.cpus() tick deltas proved unreliable there (null, or spurious 100 % / 33 %): use `top` instead.
  const cpuPct = process.platform === 'darwin' ? darwinCpuPct() : b.total > a.total ? +(100 * (1 - (b.idle - a.idle) / (b.total - a.total))).toFixed(1) : null;
  return { sampledMs: ms, ...attributeLoad(perProcess, ownPids(), total, cpuPct, gpuMax, cpuMax) };
}

/** Pure decision of the pre-flight (unit-tested): external consumers, their sum, the top 5, and idle or not. */
export function attributeLoad(perProcess, own, total, cpuPct, gpuMax, cpuMax) {
  const external = perProcess ? perProcess.filter((r) => !own.has(r.pid)).sort((x, y) => y.pct - x.pct) : null;
  const externalPct = external ? +external.reduce((s, r) => s + r.pct, 0).toFixed(1) : total;
  const warnings = [];
  if (externalPct !== null && externalPct > gpuMax) {
    const who = external
      ? external.slice(0, 3).map((r) => `${r.name ?? '?'}#${r.pid}${r.profile ? ` [profile ${r.profile}]` : ''} ${r.pct} %`).join(', ')
      : 'unattributed (nvidia-smi total)';
    warnings.push(`GPU busy ${externalPct} % (> ${gpuMax} %) before the run, from: ${who}`);
  }
  if (cpuPct !== null && cpuPct > cpuMax) {
    warnings.push(`CPU busy ${cpuPct} % (> ${cpuMax} %) before the run`);
  }
  return {
    gpuPct: externalPct,
    gpuTotalNvidiaSmi: total,
    gpuSource: external ? 'GPU Engine counters per process (own process tree excluded)' : total !== null ? 'nvidia-smi total (no per-process counters)' : 'unavailable',
    gpuTopExternal: external ? external.slice(0, 5) : null,
    cpuPct,
    idle: warnings.length === 0,
    warnings,
  };
}

/** The `--user-data-dir` folder name of a browser process (its profile), or null. */
export function profileFromCommandLine(cmd) {
  const m = /--user-data-dir=(?:"([^"]+)"|(\S+))/.exec(cmd ?? '');
  const dir = m ? (m[1] ?? m[2]) : null;
  return dir ? dir.replace(/[\\/]+$/, '').split(/[\\/]/).pop() : null;
}

function browserProfile(pid) {
  try {
    const cmd =
      process.platform === 'win32'
        ? execFileSync('powershell', ['-NoProfile', '-Command', `(Get-CimInstance Win32_Process -Filter "ProcessId=${Number(pid)}").CommandLine`], { encoding: 'utf8', timeout: 8000 })
        : execFileSync('ps', ['-o', 'args=', '-p', String(Number(pid))], { encoding: 'utf8', timeout: 5000 });
    return profileFromCommandLine(cmd);
  } catch {
    return null;
  }
}

/** macOS CPU utilisation from the 2nd sample of `top -l 2` ("CPU usage: x% user, y% sys, z% idle"); null if unparsable. */
function darwinCpuPct() {
  try {
    const out = execFileSync('top', ['-l', '2', '-n', '0', '-s', '1'], { encoding: 'utf8', timeout: 10000 });
    return parseTopIdle(out);
  } catch {
    return null;
  }
}

/** Pure parser (tested): utilisation % = 100 − idle % of the LAST "CPU usage" line (the first sample is since boot). */
export function parseTopIdle(text) {
  const lines = String(text).split(/\r?\n/).filter((l) => /CPU usage:/.test(l));
  const m = /([\d.]+)%\s*idle/.exec(lines.at(-1) ?? '');
  return m ? +(100 - Number(m[1])).toFixed(1) : null;
}

function processTable() {
  if (process.platform !== 'win32') {
    return [];
  }
  try {
    const out = execFileSync(
      'powershell.exe',
      ['-NoProfile', '-NonInteractive', '-Command', 'Get-CimInstance Win32_Process | Select-Object ProcessId,ParentProcessId,Name,CommandLine | ConvertTo-Json -Compress'],
      { encoding: 'utf8', timeout: 20000, maxBuffer: 64 * 1024 * 1024 },
    );
    return JSON.parse(out);
  } catch {
    return [];
  }
}

/**
 * Waits (≤ `timeoutMs`) until no browser launched by playwright-core is still running from a run that has ended:
 * our own children after a pass closed its browser, or orphans of an earlier invocation (profile dir
 * `playwright_chromiumdev_profile-*` whose launcher is gone). Returns what was still alive at the end, for the record.
 */
export async function waitForBrowsersGone(timeoutMs = 10000) {
  const t0 = Date.now();
  for (;;) {
    const table = processTable();
    const alive = new Set(table.map((p) => p.ProcessId));
    const own = new Set([process.pid]);
    let grew = true;
    while (grew) {
      grew = false;
      for (const p of table) {
        if (own.has(p.ParentProcessId) && !own.has(p.ProcessId)) {
          own.add(p.ProcessId);
          grew = true;
        }
      }
    }
    const lingering = table.filter(
      (p) =>
        /chrome/i.test(p.Name ?? '') &&
        /playwright_chromiumdev_profile/.test(p.CommandLine ?? '') &&
        !/--type=/.test(p.CommandLine ?? '') &&
        (own.has(p.ProcessId) || !alive.has(p.ParentProcessId)),
    );
    if (lingering.length === 0 || Date.now() - t0 > timeoutMs) {
      return { waitedMs: Date.now() - t0, lingering: lingering.map((p) => p.ProcessId) };
    }
    await new Promise((r) => setTimeout(r, 500));
  }
}
