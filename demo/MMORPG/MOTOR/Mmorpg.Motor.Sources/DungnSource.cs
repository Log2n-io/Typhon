using Mmorpg.Dungn.Bundle;
using Mmorpg.Dungn.Tiles;

namespace Mmorpg.Motor.Sources;

/// <summary>A tile asset as MOTOR needs it: its colliders (asset frame) and its tile anchor offset (ASSET_FORMAT §5.4).</summary>
public sealed record TileColliders(LocalCollider[] Colliders, double AnchorX, double AnchorY, double AnchorZ);

/// <summary>
/// DUNGN bundle (DUNGN README §4: manifest + tiles.bin, decoded by DUNGN's codecs) → world colliders. Grid pieces sit at their
/// slot anchor (cell centre, edge middle or vertex, 4 m grid, level k at y = −4k) plus the asset's anchor offset turned by
/// the piece's quarter turns, as DUNGN's <c>ColliderRaster.Anchor</c>; free pieces at origin + their position.
/// </summary>
public static class DungnSource
{
    /// <summary>
    /// Door ids: a <c>door</c> collider gets <c>index + 1</c> of the manifest door record whose openable boxes
    /// (<see cref="DoorInfo.Colliders"/>, dungeon frame, level-local y) contain its footprint centre on the same level, so the step's
    /// <c>doorsOpen</c> bitset opens one door at a time (bit = record index + 1). A door collider that matches no record gets
    /// <paramref name="unmatchedDoorId"/> and is counted in <paramref name="unmatchedDoors"/>.
    /// </summary>
    public static List<PlacedCollider> Colliders(DungeonManifest m, ReadOnlySpan<byte> tilesBin, Func<string, TileColliders> resolve, ushort unmatchedDoorId,
        List<string> sources = null)
        => Colliders(m, tilesBin, resolve, unmatchedDoorId, out _, sources);

    public static List<PlacedCollider> Colliders(DungeonManifest m, ReadOnlySpan<byte> tilesBin, Func<string, TileColliders> resolve, ushort unmatchedDoorId,
        out int unmatchedDoors, List<string> sources = null)
    {
        unmatchedDoors = 0;
        (_, _, List<PlacedPiece> grid, List<FreePiece> free) = TilesCodec.Decode(tilesBin);
        double cell = m.Frame.CellM;
        double levelM = m.Frame.LevelM;
        double ox = m.Frame.Origin[0];
        double oy = m.Frame.Origin[1];
        double oz = m.Frame.Origin[2];
        var cache = new Dictionary<int, TileColliders>();
        TileColliders Get(int asset) => cache.TryGetValue(asset, out TileColliders t) ? t : cache[asset] = resolve(m.Assets[asset].Id);
        var result = new List<PlacedCollider>();
        foreach (PlacedPiece p in grid)
        {
            TileColliders t = Get(p.Asset);
            DetMath.QuarterTurn(p.Rot, out double c, out double s);
            double ax = p.I * cell + (p.Slot is PieceSlot.Cell or PieceSlot.EdgeX ? cell / 2 : 0);
            double az = p.J * cell + (p.Slot is PieceSlot.Cell or PieceSlot.EdgeZ ? cell / 2 : 0);
            double x = ox + ax + t.AnchorX * c + t.AnchorZ * s;
            double z = oz + az - t.AnchorX * s + t.AnchorZ * c;
            double y = oy - levelM * p.Level + t.AnchorY;
            foreach (LocalCollider l in t.Colliders)
            {
                PlacedCollider pc = Placement.Place(in l, x, y, z, c, s, 1, unmatchedDoorId);
                if (pc.Role == ColliderRole.Door)
                {
                    ushort id = DoorId(m, p.Level, pc.Cx - ox, pc.Cz - oz);
                    if (id != 0)
                    {
                        pc.DoorId = id;
                    }
                    else
                    {
                        unmatchedDoors++;
                    }
                }
                result.Add(pc);
                sources?.Add($"{m.Assets[p.Asset].Id} grid r{p.Rot} ({p.I},{p.J},L{p.Level})");
            }
        }
        foreach (FreePiece p in free)
        {
            TileColliders t = Get(p.Asset);
            DetMath.QuarterTurn(p.Rot, out double c, out double s);
            foreach (LocalCollider l in t.Colliders)
            {
                result.Add(Placement.Place(in l, ox + p.X, oy + p.Y, oz + p.Z, c, s, 1, unmatchedDoorId));
                sources?.Add($"{m.Assets[p.Asset].Id} free");
            }
        }
        return result;
    }

    /// <summary>Record index + 1 of the door whose openable box holds (x, z) (dungeon frame) on <paramref name="level"/>; 0 = none.</summary>
    private static ushort DoorId(DungeonManifest m, int level, double x, double z)
    {
        const double Eps = 0.05;
        for (int k = 0; k < m.Doors.Count; k++)
        {
            DoorInfo d = m.Doors[k];
            if (d.Level != level)
            {
                continue;
            }
            foreach (double[] b in d.Colliders)
            {
                if (x >= b[0] - Eps && x <= b[3] + Eps && z >= b[2] - Eps && z <= b[5] + Eps)
                {
                    return (ushort)(k + 1);
                }
            }
        }
        return 0;
    }
}
