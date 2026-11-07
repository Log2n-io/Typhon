namespace Mmorpg.Terra;

/// <summary>
/// A terrain overlay folded into the fine bake (DYNTR's city stamps, ask A of rnd-dynamic-terrain.md §5). Every derived byte
/// (diagonal, zones, surface, ground colour, scatter, dressing, AO) then follows the stamped heights, because TERRA derives
/// them from the posts it bakes; nothing is post-processed.
/// <para>Contract:</para>
/// <list type="number">
/// <item>Pure functions of global coordinates (and of the overlay's own immutable state): a border post is asked the same
/// question by both chunks, so seams stay bit-identical. Build a new overlay (and a new <see cref="Plan.WorldPlan.WithOverlay"/>
/// view) per edit; never mutate one in place.</item>
/// <item>No overlay, or one that returns <c>h</c> unchanged, false and no surface everywhere, bakes today's bytes.</item>
/// <item>Water is TERRA's: <see cref="Height"/> is never asked for a post in water; a changed post that is a corner of a wet
/// cell is reverted; a dry post is never lowered below the water level it borders (<see cref="PostContext.WaterLevel"/>).
/// Wet bits, water levels and surfaces of wet cells stay those of the base terrain.</item>
/// </list>
/// </summary>
public interface ITerrainOverlay
{
    /// <summary>
    /// The post's height. <paramref name="h"/> is the base terrain after pads, roads and water carving (what the bake would
    /// store); return it unchanged outside the overlay.
    /// </summary>
    double Height(double x, double z, double h, in PostContext ctx);

    /// <summary>Whether no scatter instance may stand at <c>(x, z)</c> (applied like the pad and road masks).</summary>
    bool ClearsScatter(double x, double z);

    /// <summary>A surface id (<c>Surfaces.Table</c> index) for the dry cell centred at <c>(x, z)</c>, or false to keep TERRA's.</summary>
    bool TryGetSurface(double x, double z, out byte surface);
}

/// <summary>What TERRA knows about a post when it asks <see cref="ITerrainOverlay.Height"/>.</summary>
/// <param name="BaseHeightM">The terrain before pads, roads and water (coarse cubic + detail noise).</param>
/// <param name="InPad">Inside a POI pad's flat radius.</param>
/// <param name="OnRoadBed">Inside a road's bed (half width), not on a bridge, not in a pad.</param>
/// <param name="RoadDistanceM">Distance to the nearest road centreline; +∞ without roads.</param>
/// <param name="WaterLevel">The water level the post borders (lake beside it, river bank within reach); −∞ when none. A dry
/// post is never lowered below it.</param>
public readonly record struct PostContext(double BaseHeightM, bool InPad, bool OnRoadBed, double RoadDistanceM, double WaterLevel);
