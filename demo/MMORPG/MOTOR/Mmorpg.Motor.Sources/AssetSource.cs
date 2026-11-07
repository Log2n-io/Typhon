using Mmorpg.Asset;

namespace Mmorpg.Motor.Sources;

/// <summary>ASSET <see cref="ColliderInfo"/> (ASSET_FORMAT §5.6 + rev 55 OBB) → <see cref="LocalCollider"/>. Parsing stays ASSET's.</summary>
public static class AssetSource
{
    /// <summary>
    /// Converts a descriptor's <c>colliders</c>. MOTOR reads <c>obb</c> natively, so <c>colliders_aabb</c> is never needed; an
    /// unknown shape fails (OBB rule 3: never skip a collider).
    /// </summary>
    public static LocalCollider[] ToLocal(IReadOnlyList<ColliderInfo> colliders)
    {
        var result = new LocalCollider[colliders.Count];
        for (int k = 0; k < colliders.Count; k++)
        {
            ColliderInfo c = colliders[k];
            var l = new LocalCollider { Role = Role(c.Role) };
            switch (c.Shape)
            {
                case "box":
                    l.Shape = ColliderShape.Obb;
                    (l.Cx, l.Cy, l.Cz) = (c.Center[0], c.Center[1], c.Center[2]);
                    (l.Hx, l.Hy, l.Hz) = (c.Size[0] * 0.5, c.Size[1] * 0.5, c.Size[2] * 0.5);
                    (l.Ax, l.Az) = (1, 0);
                    break;
                case "obb":
                    l.Shape = ColliderShape.Obb;
                    (l.Cx, l.Cy, l.Cz) = (c.Center[0], c.Center[1], c.Center[2]);
                    (l.Hx, l.Hy, l.Hz) = (c.Half[0], c.Half[1], c.Half[2]);
                    (l.Ax, l.Az) = (c.AxisX[0], c.AxisX[1]);
                    break;
                case "cylinder":
                    l.Shape = ColliderShape.Cylinder;
                    (l.Cx, l.Cy, l.Cz) = (c.Center[0], c.Center[1], c.Center[2]);
                    l.Hy = c.Height * 0.5;
                    l.Radius = c.Radius;
                    break;
                case "ramp":
                    l.Shape = ColliderShape.Ramp;
                    (l.Fx, l.Fy, l.Fz) = (c.From[0], c.From[1], c.From[2]);
                    (l.Tx, l.Ty, l.Tz) = (c.To[0], c.To[1], c.To[2]);
                    l.Width = c.Width;
                    break;
                default:
                    throw new NotSupportedException($"MOTOR: collider shape '{c.Shape}' is unknown");
            }
            result[k] = l;
        }
        return result;
    }

    private static ColliderRole Role(string role) => role switch
    {
        "obstacle" => ColliderRole.Obstacle,
        "wall" => ColliderRole.Wall,
        "floor" => ColliderRole.Floor,
        "door" => ColliderRole.Door,
        _ => throw new NotSupportedException($"MOTOR: collider role '{role}' is unknown"),
    };
}
