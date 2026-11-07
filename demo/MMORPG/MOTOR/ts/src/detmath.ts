// Twin of Mmorpg.Motor/DetMath.cs: + − × / floor only (D4), pinned by golden/yaw.json over all 65 536 u16 yaws.

const PI_OVER_2 = 1.57079632679489661923;
const PI_OVER_2_HI = 1.5707963267341256;
const PI_OVER_2_LO = 6.077100506506192e-11;

/** cos/sin output (reused by the caller). */
export interface CosSin {
  cos: number;
  sin: number;
}

export function sinCos(a: number, out: CosSin): void {
  const q = Math.floor(a / PI_OVER_2 + 0.5);
  const r = a - q * PI_OVER_2_HI - q * PI_OVER_2_LO;
  const r2 = r * r;
  const s = r * (1 + r2 * (-1.0 / 6 + r2 * (1.0 / 120 + r2 * (-1.0 / 5040 + r2 * (1.0 / 362880 + r2 * (-1.0 / 39916800
    + r2 * (1.0 / 6227020800 + r2 * (-1.0 / 1307674368000 + r2 * (1.0 / 355687428096000)))))))));
  const c = 1 + r2 * (-0.5 + r2 * (1.0 / 24 + r2 * (-1.0 / 720 + r2 * (1.0 / 40320 + r2 * (-1.0 / 3628800
    + r2 * (1.0 / 479001600 + r2 * (-1.0 / 87178291200 + r2 * (1.0 / 20922789888000))))))));
  switch (q & 3) {
    case 0:
      out.sin = s;
      out.cos = c;
      break;
    case 1:
      out.sin = c;
      out.cos = -s;
      break;
    case 2:
      out.sin = -s;
      out.cos = -c;
      break;
    default:
      out.sin = -c;
      out.cos = s;
      break;
  }
}

/** cos ψ, sin ψ of a TERRA instance yaw (u16, ψ = yaw · 2π / 65536); quarter turns exact. */
export function yawU16(yaw: number, out: CosSin): void {
  yaw &= 0xffff;
  if ((yaw & 0x3fff) === 0) {
    quarterTurn(yaw >> 14, out);
    return;
  }
  sinCos(yaw * (Math.PI / 32768), out);
}

/** cos, sin of q quarter turns (+90° about +Y each: +Z → +X), exact. */
export function quarterTurn(q: number, out: CosSin): void {
  switch (q & 3) {
    case 0:
      out.cos = 1;
      out.sin = 0;
      break;
    case 1:
      out.cos = 0;
      out.sin = 1;
      break;
    case 2:
      out.cos = -1;
      out.sin = 0;
      break;
    default:
      out.cos = 0;
      out.sin = -1;
      break;
  }
}
