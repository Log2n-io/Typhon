// Twin of Mmorpg.Motor/Colliders.cs.

export const ColliderShape = { None: 0, Obb: 1, Cylinder: 2, Ramp: 3 } as const;
export const ColliderRole = { None: 0, Obstacle: 1, Wall: 2, Floor: 3, Door: 4 } as const;

/** One collider in its asset frame (fixture JSON uses the same field names). */
export interface LocalCollider {
  shape: number;
  role: number;
  cx: number;
  cy: number;
  cz: number;
  hx: number;
  hy: number;
  hz: number;
  ax: number;
  az: number;
  radius: number;
  fx: number;
  fy: number;
  fz: number;
  tx: number;
  ty: number;
  tz: number;
  width: number;
}

/** A collider in world space. */
export interface PlacedCollider {
  shape: number;
  role: number;
  doorId: number;
  cx: number;
  cz: number;
  y0: number;
  y1: number;
  hx: number;
  hz: number;
  ax: number;
  az: number;
  radius: number;
  fx: number;
  fy: number;
  fz: number;
  tx: number;
  ty: number;
  tz: number;
  halfWidth: number;
}

function blank(shape: number, role: number, doorId: number): PlacedCollider {
  return { shape, role, doorId, cx: 0, cz: 0, y0: 0, y1: 0, hx: 0, hz: 0, ax: 0, az: 0, radius: 0, fx: 0, fy: 0, fz: 0, tx: 0, ty: 0, tz: 0, halfWidth: 0 };
}

/** Asset frame → world: world = position + R(ψ)·(scale · local) (README §2). */
export function place(l: LocalCollider, x: number, y: number, z: number, cos: number, sin: number, scale: number, doorId: number): PlacedCollider {
  const c = blank(l.shape, l.role, l.role === ColliderRole.Door ? doorId : 0);
  switch (l.shape) {
    case ColliderShape.Obb: {
      const px = l.cx * scale;
      const pz = l.cz * scale;
      c.cx = x + px * cos + pz * sin;
      c.cz = z - px * sin + pz * cos;
      c.y0 = y + (l.cy - l.hy) * scale;
      c.y1 = y + (l.cy + l.hy) * scale;
      c.hx = l.hx * scale;
      c.hz = l.hz * scale;
      c.ax = l.ax * cos + l.az * sin;
      c.az = -l.ax * sin + l.az * cos;
      break;
    }
    case ColliderShape.Cylinder: {
      const px = l.cx * scale;
      const pz = l.cz * scale;
      c.cx = x + px * cos + pz * sin;
      c.cz = z - px * sin + pz * cos;
      c.y0 = y + (l.cy - l.hy) * scale;
      c.y1 = y + (l.cy + l.hy) * scale;
      c.radius = l.radius * scale;
      break;
    }
    case ColliderShape.Ramp: {
      const fx = l.fx * scale;
      const fz = l.fz * scale;
      const tx = l.tx * scale;
      const tz = l.tz * scale;
      c.fx = x + fx * cos + fz * sin;
      c.fz = z - fx * sin + fz * cos;
      c.tx = x + tx * cos + tz * sin;
      c.tz = z - tx * sin + tz * cos;
      c.fy = y + l.fy * scale;
      c.ty = y + l.ty * scale;
      c.y0 = c.fy < c.ty ? c.fy : c.ty;
      c.y1 = c.fy < c.ty ? c.ty : c.fy;
      c.halfWidth = l.width * scale * 0.5;
      break;
    }
    default:
      throw new Error(`place: unknown collider shape ${l.shape}`);
  }
  return c;
}
