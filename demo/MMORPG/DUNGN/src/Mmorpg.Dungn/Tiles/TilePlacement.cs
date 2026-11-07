using Mmorpg.Dungn.Grid;

namespace Mmorpg.Dungn.Tiles;

/// <summary>Slot of a grid piece in <c>tiles.bin</c> (README §4.2).</summary>
public enum PieceSlot : byte
{
    Cell = 0,
    EdgeX = 1,
    EdgeZ = 2,
    Vertex = 3,
}

/// <summary>
/// A structure piece at an integer grid slot: exact, no float. World position = origin + slot anchor · cell_m, with
/// y = −level · level_m; yaw = <see cref="Rot"/> · 90° about +Y (+Z → +X for 1).
/// </summary>
public readonly record struct PlacedPiece(ushort Asset, PieceSlot Slot, byte Rot, short I, short J, sbyte Level, byte Flags);

public sealed record AssetEntry(string Id, int Rev, TileGeometry Geometry);

/// <summary>Bundle asset table: index → asset, in order of first use (deterministic).</summary>
public sealed class AssetTable
{
    private readonly List<AssetEntry> _entries = [];
    private readonly Dictionary<string, ushort> _index = new(StringComparer.Ordinal);

    public IReadOnlyList<AssetEntry> Entries => _entries;

    public ushort Intern(TileChoice c)
    {
        if (_index.TryGetValue(c.AssetId, out ushort idx))
        {
            // One id, one asset: a second revision or geometry under the same id would silently collapse.
            AssetEntry e = _entries[idx];
            if (e.Rev != c.Rev || !ReferenceEquals(e.Geometry, c.Geometry) && e.Geometry != c.Geometry)
            {
                throw new InvalidOperationException($"asset {c.AssetId} interned with two revisions or geometries");
            }

            return idx;
        }

        idx = checked((ushort)_entries.Count);
        _entries.Add(new AssetEntry(c.AssetId, c.Rev, c.Geometry));
        _index.Add(c.AssetId, idx);
        return idx;
    }

    public void Add(AssetEntry e)
    {
        _index.Add(e.Id, checked((ushort)_entries.Count));
        _entries.Add(e);
    }
}

/// <summary>A slot the tile source could not fill: reported, never silently skipped.</summary>
public readonly record struct PlacementGap(int Level, PieceSlot Slot, int I, int J, string Reason);

public sealed class TilePlacement
{
    public required AssetTable Assets { get; init; }

    public required List<PlacedPiece> Pieces { get; init; }

    public required List<PlacementGap> Gaps { get; init; }

    /// <summary>Cells under a broken ceiling tile (rubble below, a light shaft or a dark cap above: dressing).</summary>
    public List<(int Level, int I, int J)> BrokenCeilings { get; init; } = [];
}
