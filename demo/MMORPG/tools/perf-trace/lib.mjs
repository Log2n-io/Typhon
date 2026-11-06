// Pure analysis helpers of perf-trace (no browser): unit-tested in test/.

/** Percentile p ∈ [0, 1] of a numeric array (nearest-rank on the sorted copy); null when empty. */
export function percentile(xs, p) {
  if (xs.length === 0) {
    return null;
  }
  const s = [...xs].sort((a, b) => a - b);
  return s[Math.min(s.length - 1, Math.floor(p * s.length))];
}

export function summary(xs) {
  return { p50: percentile(xs, 0.5), p95: percentile(xs, 0.95), p99: percentile(xs, 0.99), max: xs.length ? Math.max(...xs) : null };
}

/** Least-squares line y = intercept + slope · x. Null when fewer than 2 distinct x. */
export function linearFit(points) {
  const pts = points.filter((p) => Number.isFinite(p.x) && Number.isFinite(p.y));
  const n = pts.length;
  if (n < 2) {
    return null;
  }
  const mx = pts.reduce((s, p) => s + p.x, 0) / n;
  const my = pts.reduce((s, p) => s + p.y, 0) / n;
  let sxx = 0;
  let sxy = 0;
  let syy = 0;
  for (const p of pts) {
    sxx += (p.x - mx) ** 2;
    sxy += (p.x - mx) * (p.y - my);
    syy += (p.y - my) ** 2;
  }
  if (sxx === 0) {
    return null;
  }
  const slope = sxy / sxx;
  const r2 = syy === 0 ? 1 : (sxy * sxy) / (sxx * syy);
  return { slope, intercept: my - slope * mx, r2, points: n };
}

/** Substitutes every `$v` in a setup expression. Numbers stay numbers; anything else is JSON-quoted. */
export function substitute(expr, v) {
  const literal = typeof v === 'number' || /^-?\d+(\.\d+)?$/.test(String(v)) ? String(v) : JSON.stringify(v);
  return expr.replaceAll('$v', literal);
}

export function round3(v) {
  return v === null || v === undefined || !Number.isFinite(v) ? null : +v.toFixed(3);
}

export function roundAll(o) {
  return Object.fromEntries(Object.entries(o).map(([k, v]) => [k, round3(v)]));
}

/**
 * Flags a GPU-time series that cannot be trusted. Observed on ANGLE/D3D11 with vsync on (AVATR and TERRA, 2026-11-06):
 * EXT_disjoint_timer_query_webgl2 frame times are bimodal, a cluster at ~one vsync period (the query spans the wait for
 * a free swap-chain buffer) and a cluster at the real cost. Rule: unreliable when ≥ 5 % of samples sit within ±15 % of
 * the vsync period while the median is below half of it, or when p95 > 4 × p50 and p95 > half the period.
 */
export function gpuReliability(samples, periodMs) {
  if (samples.length === 0) {
    return { reliable: false, reason: 'no samples' };
  }
  const p50 = percentile(samples, 0.5);
  const p95 = percentile(samples, 0.95);
  const nearVsync = samples.filter((v) => v >= 0.85 * periodMs && v <= 1.15 * periodMs).length / samples.length;
  if (nearVsync >= 0.05 && p50 < 0.5 * periodMs) {
    return { reliable: false, reason: `bimodal: ${(nearVsync * 100).toFixed(0)} % of samples ≈ one vsync period (${periodMs.toFixed(2)} ms)` };
  }
  if (p50 >= 0.85 * periodMs && p50 <= 1.15 * periodMs) {
    return { reliable: false, reason: `median ≈ one vsync period (${periodMs.toFixed(2)} ms): the query spans a present wait` };
  }
  if (p95 > 4 * p50 && p95 > 0.5 * periodMs) {
    return { reliable: false, reason: `heavy tail: p95 ${p95.toFixed(2)} > 4 × p50 ${p50.toFixed(2)}` };
  }
  return { reliable: true, reason: null };
}

/**
 * Aggregates a CDP HeapProfiler sampling profile by call site: top `n` by self size, with GC'd objects included when the
 * profile was started with includeObjectsCollectedBy{Major,Minor}GC (allocation volume, not just what survived).
 */
export function topAllocations(profile, n, seconds) {
  const bySite = new Map();
  let total = 0;
  const walk = (node) => {
    if (node.selfSize > 0) {
      const f = node.callFrame;
      const key = `${f.functionName || '(anonymous)'}|${f.url}|${f.lineNumber}|${f.columnNumber}`;
      const e = bySite.get(key) ?? { function: f.functionName || '(anonymous)', url: f.url, line: f.lineNumber + 1, column: f.columnNumber + 1, bytes: 0 };
      e.bytes += node.selfSize;
      bySite.set(key, e);
      total += node.selfSize;
    }
    for (const c of node.children ?? []) {
      walk(c);
    }
  };
  walk(profile.head);
  const top = [...bySite.values()].sort((a, b) => b.bytes - a.bytes).slice(0, n);
  return {
    sampledBytes: total,
    bytesPerSecond: seconds > 0 ? Math.round(total / seconds) : null,
    top: top.map((e) => ({ ...e, share: total > 0 ? +(e.bytes / total).toFixed(3) : 0 })),
  };
}

/**
 * Aggregates a CDP Profiler (sampling CPU) profile by function: self time from sample counts × mean sampling interval.
 * Returns the top `n` by self time, and the share of non-idle samples.
 */
export function topSelfTime(profile, n) {
  const byId = new Map(profile.nodes.map((node) => [node.id, node]));
  const hits = new Map();
  for (const id of profile.samples ?? []) {
    hits.set(id, (hits.get(id) ?? 0) + 1);
  }
  const total = (profile.samples ?? []).length;
  const span = (profile.endTime - profile.startTime) / 1000; // µs → ms
  const msPerSample = total > 0 ? span / total : 0;
  const bySite = new Map();
  let busy = 0;
  for (const [id, count] of hits) {
    const f = byId.get(id)?.callFrame;
    if (!f) {
      continue;
    }
    const name = f.functionName || '(anonymous)';
    if (name === '(idle)' || name === '(program)') {
      continue;
    }
    busy += count;
    const key = `${name}|${f.url}|${f.lineNumber}`;
    const e = bySite.get(key) ?? { function: name, url: f.url, line: f.lineNumber + 1, samples: 0 };
    e.samples += count;
    bySite.set(key, e);
  }
  const top = [...bySite.values()].sort((a, b) => b.samples - a.samples).slice(0, n);
  return {
    samples: total,
    busyShare: total > 0 ? +(busy / total).toFixed(3) : 0,
    top: top.map((e) => ({ ...e, selfMs: +(e.samples * msPerSample).toFixed(2), share: busy > 0 ? +(e.samples / busy).toFixed(3) : 0 })),
  };
}

/** ANGLE backend for a platform: win32 → d3d11, darwin → metal, others → default (no flag); `override` wins. */
export function angleBackend(platform, override) {
  if (override) {
    return override;
  }
  return platform === 'win32' ? 'd3d11' : platform === 'darwin' ? 'metal' : 'default';
}

/** True for software WebGL renderers (SwiftShader, llvmpipe, "Software"): never evidence. */
export function isSoftwareRenderer(renderer) {
  return /swiftshader|llvmpipe|software/i.test(String(renderer ?? ''));
}
