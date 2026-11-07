/**
 * THROWAWAY test terrain (README §7 IK bench / Play): AVATR's bench only. TERRA owns the real terrain; nothing outside
 * `src/bench/` may import this. Pure: the layout is data, `heightAt` is the ground the throwaway mover clamps to, and
 * the Babylon side builds its meshes from the same data (bench/throwaway-terrain-mesh.ts).
 *
 * Layout (metres, +x east, +z north): flat ground everywhere at y = 0; along x = 4…, one lane per feature, 4 m wide:
 * ramps of 10/20/30/40° up to a 2 m plateau, stairs of 0.2/0.3/0.4 m rise (0.4 m tread) up to ~2 m, and a bumpy patch.
 */

export type Feature =
  | { readonly kind: 'ramp'; readonly x0: number; readonly z0: number; readonly width: number; readonly angleDeg: number; readonly top: number; readonly plateau: number }
  | { readonly kind: 'stairs'; readonly x0: number; readonly z0: number; readonly width: number; readonly rise: number; readonly tread: number; readonly steps: number; readonly plateau: number }
  | { readonly kind: 'bumps'; readonly x0: number; readonly z0: number; readonly size: number; readonly amplitude: number; readonly wavelength: number };

const LANE = 4;
const GAP = 1;
const TOP = 2;
const PLATEAU = 3;

/** The bench layout: ramps, stairs and a bumpy patch, side by side along z. */
export function benchLayout(): readonly Feature[] {
  const out: Feature[] = [];
  let z = 0;
  for (const a of [10, 20, 30, 40]) {
    out.push({ kind: 'ramp', x0: 4, z0: z, width: LANE, angleDeg: a, top: TOP, plateau: PLATEAU });
    z += LANE + GAP;
  }
  for (const r of [0.2, 0.3, 0.4]) {
    out.push({ kind: 'stairs', x0: 4, z0: z, width: LANE, rise: r, tread: 0.4, steps: Math.round(TOP / r), plateau: PLATEAU });
    z += LANE + GAP;
  }
  out.push({ kind: 'bumps', x0: 4, z0: z, size: 8, amplitude: 0.15, wavelength: 1.6 });
  return out;
}

/** Horizontal extent along x of a ramp or stairs (up part + plateau). */
export function featureLength(f: Feature): number {
  switch (f.kind) {
    case 'ramp':
      return f.top / Math.tan((f.angleDeg * Math.PI) / 180) + f.plateau;
    case 'stairs':
      return f.steps * f.tread + f.plateau;
    case 'bumps':
      return f.size;
  }
}

/** Ground height of one feature at (x, z), or null outside it. */
export function featureHeight(f: Feature, x: number, z: number): number | null {
  if (f.kind === 'bumps') {
    if (x < f.x0 || x > f.x0 + f.size || z < f.z0 || z > f.z0 + f.size) {
      return null;
    }
    const k = (2 * Math.PI) / f.wavelength;
    // ≥ 0 and 0 on the patch border: no lip where it meets the flat ground
    const edge = Math.sin((Math.PI * (x - f.x0)) / f.size) * Math.sin((Math.PI * (z - f.z0)) / f.size);
    return f.amplitude * edge * (1 + Math.sin(k * (x - f.x0)) * Math.sin(k * (z - f.z0))) * 0.5;
  }
  if (z < f.z0 || z > f.z0 + f.width || x < f.x0 || x > f.x0 + featureLength(f)) {
    return null;
  }
  const u = x - f.x0;
  if (f.kind === 'ramp') {
    return Math.min(f.top, u * Math.tan((f.angleDeg * Math.PI) / 180));
  }
  // stairs: step i (1-based) covers [ (i − 1) × tread, i × tread ), height i × rise; the plateau stays at the top
  const i = Math.min(f.steps, Math.floor(u / f.tread) + 1);
  return i * f.rise;
}

/** Ground height at (x, z): the highest feature there, else the flat ground (0). */
export function heightAt(layout: readonly Feature[], x: number, z: number): number {
  let h = 0;
  for (const f of layout) {
    const fh = featureHeight(f, x, z);
    if (fh !== null && fh > h) {
      h = fh;
    }
  }
  return h;
}
