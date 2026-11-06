/**
 * Translation-delta retarget (README §4.5). Pure: no Babylon.
 *
 * KayKit clips key translation on every joint, so playing them verbatim imposes the ANIMATION file's rest proportions
 * on the character: the 9 Rig_Large characters whose `head` rests 0.115 m higher get their head pulled into the torso.
 * But a pure rotation-only retarget is wrong for this pack: the M1 audit found authored translation motion on non-root
 * joints (Running_A `upperleg.l` z ±0.10 m: hip swing; `upperarm` shrugs). Rule, for every joint:
 *
 *   t = restCharacter + (tClip − restAnimset) × s,   s = hipsRest(character).y / hipsRest(animset).y
 *
 * - a joint keyed at the animset rest all along (the Large `head`) gets exactly the character's rest: the pop is gone;
 * - authored motion is kept as a delta, scaled with the rig (s = 1 inside a rig; Medium → Large ≈ 2.56);
 * - channels whose delta is zero throughout are dropped (the pose keeps the character rest): most joints, less sampling;
 * - rotations are kept as authored; scale channels are kept only when not constant 1 (spawn / transform clips).
 */
import { Path, type Channel, type Clip } from './clip';

export interface RestTrs {
  readonly t: readonly [number, number, number];
  readonly r: readonly [number, number, number, number];
  readonly s: readonly [number, number, number];
}

export type RestMap = ReadonlyMap<string, RestTrs>;

export const TRANSLATION_ROOT = 'hips';

export interface RetargetOptions {
  /** Tolerance, metres (and unitless for scale), under which a delta counts as zero. */
  readonly epsilon?: number;
}

function maxDeviation(values: Float32Array, ref: readonly number[], width: number): number {
  let m = 0;
  for (let k = 0; k * width < values.length; k++) {
    for (let i = 0; i < width; i++) {
      m = Math.max(m, Math.abs((values[k * width + i] ?? 0) - (ref[i] ?? 0)));
    }
  }
  return m;
}

/** The rig ratio `s` between a character and the animset its clips were authored on. */
export function rigRatio(animset: RestMap, character: RestMap): number {
  const a = animset.get(TRANSLATION_ROOT)?.t[1] ?? 0;
  const c = character.get(TRANSLATION_ROOT)?.t[1] ?? 0;
  return Math.abs(a) > 1e-6 && Math.abs(c) > 1e-6 ? c / a : 1;
}

/** Returns the clip as it must play on a character with rest `character`, from an animset with rest `animset`. */
export function retargetClip(clip: Clip, animset: RestMap, character: RestMap, options: RetargetOptions = {}): Clip {
  const eps = options.epsilon ?? 1e-4;
  const s = rigRatio(animset, character);
  const channels: Channel[] = [];
  for (const ch of clip.channels) {
    if (ch.path === Path.Rotation) {
      channels.push(ch);
      continue;
    }
    if (ch.path === Path.Scale) {
      if (maxDeviation(ch.values, [1, 1, 1], 3) > eps) {
        channels.push(ch); // spawn / transform clips animate scale: kept as authored
      }
      continue;
    }
    const src = animset.get(ch.joint)?.t ?? [ch.values[0] ?? 0, ch.values[1] ?? 0, ch.values[2] ?? 0];
    const dst = character.get(ch.joint)?.t ?? src;
    if (maxDeviation(ch.values, src, 3) <= eps) {
      continue; // keyed at the animset rest throughout: the pose keeps the character's rest
    }
    const values = new Float32Array(ch.values.length);
    for (let k = 0; k * 3 < values.length; k++) {
      for (let i = 0; i < 3; i++) {
        values[k * 3 + i] = (dst[i] ?? 0) + ((ch.values[k * 3 + i] ?? 0) - (src[i] ?? 0)) * s;
      }
    }
    channels.push({ joint: ch.joint, path: ch.path, times: ch.times, values });
  }
  return { name: clip.name, duration: clip.duration, channels };
}

export interface TranslationFinding {
  readonly clip: string;
  readonly joint: string;
  /** Max deviation over the clip from the joint's first key, metres. */
  readonly varies: number;
  /** Max deviation from the animset's rest translation, metres. */
  readonly offRest: number;
}

/** Non-root translation channels that vary in time or sit off the animset rest by more than `epsilon`. */
export function translationAudit(clips: readonly Clip[], animset: RestMap, epsilon = 1e-4): TranslationFinding[] {
  const out: TranslationFinding[] = [];
  for (const clip of clips) {
    for (const ch of clip.channels) {
      if (ch.path !== Path.Translation || ch.joint === TRANSLATION_ROOT || ch.joint === 'root') {
        continue;
      }
      const first = [ch.values[0] ?? 0, ch.values[1] ?? 0, ch.values[2] ?? 0];
      const varies = maxDeviation(ch.values, first, 3);
      const rest = animset.get(ch.joint)?.t ?? first;
      const offRest = maxDeviation(ch.values, [...rest], 3);
      if (varies > epsilon || offRest > epsilon) {
        out.push({ clip: clip.name, joint: ch.joint, varies, offRest });
      }
    }
  }
  return out;
}
