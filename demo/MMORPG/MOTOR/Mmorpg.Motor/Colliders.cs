namespace Mmorpg.Motor;

/// <summary>Collider shape (0 = none: a removed entry).</summary>
public enum ColliderShape : byte
{
    None = 0,

    /// <summary>Upright oriented box (an axis-aligned box is axis (1, 0)).</summary>
    Obb = 1,

    /// <summary>Upright cylinder, axis +Y.</summary>
    Cylinder = 2,

    /// <summary>Linear walk surface from → to, a width across; no thickness, never blocks.</summary>
    Ramp = 3,
}

/// <summary>ASSET_FORMAT §5.6 roles (0 = none).</summary>
public enum ColliderRole : byte
{
    None = 0,
    Obstacle = 1,
    Wall = 2,
    Floor = 3,

    /// <summary>Present when its door is closed (the default), absent when open.</summary>
    Door = 4,
}

/// <summary>
/// One collider in its asset frame (ASSET_FORMAT §5.6, metres): a box becomes an <see cref="ColliderShape.Obb"/> with axis
/// (1, 0). Built by <c>Mmorpg.Motor.Sources</c> from ASSET's reader; placed with <see cref="Placement"/>.
/// </summary>
public struct LocalCollider
{
    public ColliderShape Shape;
    public ColliderRole Role;

    /// <summary>Centre (obb, cylinder).</summary>
    public double Cx, Cy, Cz;

    /// <summary>Half-extents along the box's own axes (obb); Hy = half height (cylinder).</summary>
    public double Hx, Hy, Hz;

    /// <summary>Box local +x as (x, z), unit (obb).</summary>
    public double Ax, Az;

    public double Radius;

    /// <summary>Ramp centre line and width.</summary>
    public double Fx, Fy, Fz, Tx, Ty, Tz, Width;
}

/// <summary>A collider in world space, ready for queries (README §3.1).</summary>
public struct PlacedCollider
{
    public ColliderShape Shape;
    public ColliderRole Role;

    /// <summary>Door id (≥ 1) for <see cref="ColliderRole.Door"/>; 0 = not a door.</summary>
    public ushort DoorId;

    /// <summary>Footprint centre (obb, cylinder).</summary>
    public double Cx, Cz;

    /// <summary>Vertical extent: solid [Y0, Y1]; for a ramp, the min and max of its end heights.</summary>
    public double Y0, Y1;

    /// <summary>Half-extents along / across (obb).</summary>
    public double Hx, Hz;

    /// <summary>Box local +x in world (x, z), unit (obb). Local +z = (−Az, Ax).</summary>
    public double Ax, Az;

    public double Radius;

    /// <summary>Ramp centre line and half width.</summary>
    public double Fx, Fy, Fz, Tx, Ty, Tz, HalfWidth;
}

/// <summary>Asset frame → world (README §2 yaw convention): world = position + R(ψ)·(scale · local).</summary>
public static class Placement
{
    /// <param name="cos">cos ψ (from <see cref="DetMath.YawU16"/> or <see cref="DetMath.QuarterTurn"/>).</param>
    /// <param name="sin">sin ψ.</param>
    /// <param name="doorId">Door id (≥ 1) applied to <see cref="ColliderRole.Door"/> colliders; 0 = none.</param>
    public static PlacedCollider Place(in LocalCollider l, double x, double y, double z, double cos, double sin, double scale, ushort doorId)
    {
        var c = new PlacedCollider { Shape = l.Shape, Role = l.Role, DoorId = l.Role == ColliderRole.Door ? doorId : (ushort)0 };
        switch (l.Shape)
        {
            case ColliderShape.Obb:
            {
                double px = l.Cx * scale;
                double pz = l.Cz * scale;
                c.Cx = x + px * cos + pz * sin;
                c.Cz = z - px * sin + pz * cos;
                c.Y0 = y + (l.Cy - l.Hy) * scale;
                c.Y1 = y + (l.Cy + l.Hy) * scale;
                c.Hx = l.Hx * scale;
                c.Hz = l.Hz * scale;
                c.Ax = l.Ax * cos + l.Az * sin;
                c.Az = -l.Ax * sin + l.Az * cos;
                break;
            }
            case ColliderShape.Cylinder:
            {
                double px = l.Cx * scale;
                double pz = l.Cz * scale;
                c.Cx = x + px * cos + pz * sin;
                c.Cz = z - px * sin + pz * cos;
                c.Y0 = y + (l.Cy - l.Hy) * scale;
                c.Y1 = y + (l.Cy + l.Hy) * scale;
                c.Radius = l.Radius * scale;
                break;
            }
            case ColliderShape.Ramp:
            {
                double fx = l.Fx * scale;
                double fz = l.Fz * scale;
                double tx = l.Tx * scale;
                double tz = l.Tz * scale;
                c.Fx = x + fx * cos + fz * sin;
                c.Fz = z - fx * sin + fz * cos;
                c.Tx = x + tx * cos + tz * sin;
                c.Tz = z - tx * sin + tz * cos;
                c.Fy = y + l.Fy * scale;
                c.Ty = y + l.Ty * scale;
                c.Y0 = c.Fy < c.Ty ? c.Fy : c.Ty;
                c.Y1 = c.Fy < c.Ty ? c.Ty : c.Fy;
                c.HalfWidth = l.Width * scale * 0.5;
                break;
            }
            default:
                throw new ArgumentException($"Placement: unknown collider shape {l.Shape}");
        }
        return c;
    }
}
