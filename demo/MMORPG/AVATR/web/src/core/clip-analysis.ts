/**
 * Clip analysis (README §4.7): measures what the clips do not declare.
 *
 * - natural speed: KayKit cycles play in place, so a planted foot moves backwards relative to the body at the body's
 *   speed. Natural velocity = −(mean horizontal velocity of the planted feet), in the character frame (+Z forward,
 *   +X left). A foot is planted while its height is within `plantTolerance` of its lowest point over the clip.
 * - contacts per foot as phase intervals [start, end) in [0, 1);
 * - loop: first and last poses equal within 1° on every joint.
 *
 * Pure TS: runs on any pose-core clip (retargeted for the character, so speeds are in that character's metres).
 */
import { Pose } from './pose';
import { sampleClip, type BoundClip } from './clip';
import { worldMatrices, type Topology } from './skeleton';
import { vpos } from './qmath';

export interface ClipAnalysis {
  /** Natural speed (m/s) of the body; 0 for clips without a planted-foot cycle. */
  readonly naturalSpeed: number;
  /** Unit direction of travel in the character frame, [x (left), z (forward)]; [0, 0] when naturalSpeed is 0. */
  readonly direction: readonly [number, number];
  /** Planted intervals per foot as phase fractions. */
  readonly contacts: { readonly l: readonly (readonly [number, number])[]; readonly r: readonly (readonly [number, number])[] };
  /** Share of the cycle with at least one foot planted. */
  readonly plantedShare: number;
  readonly loop: boolean;
  /** Why the clip has (or has not) a measurable gait: 'gait', 'not a loop', 'foot.l: no step ≥ x', 'too slow'. */
  readonly gait: string;
}

export interface AnalysisOptions {
  /** Height above the foot's lowest point still counted as planted (m). */
  readonly plantTolerance?: number;
  /** Shortest contact (fraction of the cycle) that counts: shorter ones are swing-phase grazes, not steps. */
  readonly minContact?: number;
  /** Track the toes when they are lower than the ankle (heel off). Default off, see `analyseClip`. */
  readonly toesCarrier?: boolean;
  /** Sample rate (Hz). */
  readonly rate?: number;
}

function angleDeg(a: Pose, b: Pose, j: number): number {
  const i = j * 4;
  const dot = Math.abs(
    (a.r[i] ?? 0) * (b.r[i] ?? 0) + (a.r[i + 1] ?? 0) * (b.r[i + 1] ?? 0) + (a.r[i + 2] ?? 0) * (b.r[i + 2] ?? 0) + (a.r[i + 3] ?? 1) * (b.r[i + 3] ?? 1),
  );
  return (2 * Math.acos(Math.min(1, dot)) * 180) / Math.PI;
}

export function analyseClip(bound: BoundClip, duration: number, topo: Topology, rest: Pose, opts: AnalysisOptions = {}): ClipAnalysis {
  const tol = opts.plantTolerance ?? 0.02; // m (KayKit Medium and Large measured alike; see README §4.7)
  const minContact = opts.minContact ?? 0.05;
  const rate = opts.rate ?? 60;
  const n = Math.max(2, Math.round(duration * rate));
  const dt = duration / n;
  // Contact point per foot: the ankle (`foot.*`) during heel strike and flat stance, the toes once the heel lifts (a run's
  // stance rolls onto the toes: tracking the ankle alone saw 2 % contacts on Running_A). Each sample keeps whichever of the
  // two is closer to its own lowest height.
  const feet = [topo.joints.index.get('foot.l') ?? -1, topo.joints.index.get('foot.r') ?? -1];
  const toes = [topo.joints.index.get('toes.l') ?? -1, topo.joints.index.get('toes.r') ?? -1];
  const joint: [number, number, number][][] = [[], [], [], []]; // foot.l, foot.r, toes.l, toes.r
  const pose = new Pose(rest.count);
  const first = new Pose(rest.count);
  const world = new Float32Array(rest.count * 16);
  // samples 0..n inclusive: n intervals over the cycle
  const pos: [number, number, number][][] = [[], []];
  for (let i = 0; i <= n; i++) {
    pose.copyFrom(rest);
    sampleClip(bound, i * dt, pose);
    if (i === 0) {
      first.copyFrom(pose);
    }
    worldMatrices(topo, pose, world);
    [...feet, ...toes].forEach((j, k) => {
      if (j >= 0) {
        joint[k]?.push(vpos(world, j));
      }
    });
  }
  const minOf = (t: readonly [number, number, number][]): number => (t.length ? Math.min(...t.map((q) => q[1])) : 0);
  /** Which joint (0 = ankle, 1 = toes) carries foot k at sample i. */
  const carrier: number[][] = [[], []];
  for (let k = 0; k < 2; k++) {
    const f = joint[k] ?? [];
    const t = joint[k + 2] ?? [];
    const fMin = minOf(f);
    const tMin = minOf(t);
    for (let i = 0; i < f.length; i++) {
      const fq = f[i] as [number, number, number];
      const tq = t[i];
      // Ankle only for now: the foot-slide AC tracks the ankle, and the toes carrier made matched-speed slide WORSE
      // (34 → 160 mm). Kept as a switch for the M4 foot-IK spike, where the contact point matters.
      const useToes = opts.toesCarrier === true && tq !== undefined && tq[1] - tMin < fq[1] - fMin;
      carrier[k]?.push(useToes ? 1 : 0);
      // height relative to the carrier's own lowest point, position of the carrier
      pos[k]?.push(useToes && tq ? [tq[0], tq[1] - tMin, tq[2]] : [fq[0], fq[1] - fMin, fq[2]]);
    }
  }
  let loop = true;
  for (let j = 0; j < rest.count; j++) {
    if (angleDeg(first, pose, j) > 1) {
      loop = false;
      break;
    }
  }
  const planted: boolean[][] = pos.map((track) => {
    if (track.length === 0) {
      return [];
    }
    const minY = Math.min(...track.map((q) => q[1]));
    return track.map((q) => q[1] <= minY + tol);
  });
  // Planted-foot velocities (consecutive planted samples inside contacts long enough to be steps), reduced by the median
  // per axis: robust to the frames where the foot lands or rolls off.
  const vxs: number[] = [];
  const vzs: number[] = [];
  pos.forEach((track, k) => {
    const pl = planted[k] ?? [];
    let runStart = -1;
    for (let i = 0; i <= track.length; i++) {
      if (i < track.length && pl[i]) {
        if (runStart < 0) {
          runStart = i;
        }
        continue;
      }
      if (runStart >= 0 && (i - runStart) / n >= minContact) {
        for (let q = runStart + 1; q < i; q++) {
          const a = track[q - 1];
          const b = track[q];
          if (a && b && carrier[k]?.[q - 1] === carrier[k]?.[q]) {
            vxs.push((b[0] - a[0]) / dt);
            vzs.push((b[2] - a[2]) / dt);
          }
        }
      }
      runStart = -1;
    }
  });
  // mean, not median: the mean matched the foot-slide metric (median read 15 % slow on Walking_A)
  const mean = (v: number[]): number => (v.length ? v.reduce((a, b) => a + b, 0) / v.length : 0);
  const m = vxs.length;
  const vx = mean(vxs);
  const vz = mean(vzs);
  const intervals = (pl: readonly boolean[]): [number, number][] => {
    const out: [number, number][] = [];
    let s = -1;
    for (let i = 0; i < n; i++) {
      if (pl[i] && s < 0) {
        s = i;
      } else if (!pl[i] && s >= 0) {
        out.push([s / n, i / n]);
        s = -1;
      }
    }
    if (s >= 0) {
      out.push([s / n, 1]);
    }
    return out;
  };
  let any = 0;
  for (let i = 0; i < n; i++) {
    if (planted[0]?.[i] || planted[1]?.[i]) {
      any++;
    }
  }
  // A gait: a looping clip where each foot has at least one real step (a contact ≥ minContact) and lifts off. Attacks,
  // idles, poses and one-shots report 0 (their foot shuffles are not a travel speed).
  const steps = (pl: readonly boolean[]): boolean => intervals(pl).some(([a, b]) => b - a >= minContact) && pl.some((p) => !p);
  const longest = (pl: readonly boolean[]): number => Math.max(0, ...intervals(pl).map(([a, b]) => b - a));
  const raw = m > 0 ? Math.hypot(vx, vz) : 0;
  let gait = 'gait';
  if (!loop) {
    gait = 'not a loop';
  } else {
    planted.forEach((pl, k) => {
      if (gait === 'gait' && !steps(pl)) {
        gait = `foot.${k === 0 ? 'l' : 'r'}: longest contact ${longest(pl).toFixed(2)} of the cycle${pl.some((p) => !p) ? '' : ', never lifts'}`;
      }
    });
    if (gait === 'gait' && raw <= 0.05) {
      gait = 'too slow';
    }
  }
  const speed = gait === 'gait' ? raw : 0;
  return {
    naturalSpeed: speed,
    direction: speed > 0 ? [-vx / speed, -vz / speed] : [0, 0],
    contacts: { l: intervals(planted[0] ?? []), r: intervals(planted[1] ?? []) },
    plantedShare: any / n,
    loop,
    gait,
  };
}
