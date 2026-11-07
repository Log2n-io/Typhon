# 11. Oriented box colliders (OBB)

**Status:** ✅ format revision 55, catalogue 69 (2026-11-07). Approved by mmo-main (with the `axis_x` change: no
sin/cos in twinned code, D4/D7) and mmo-dungn (with the two text fixes below). It changes
the contract that DUNGN's walk raster reads, and later MOTOR and PATHS.

## Why

`mm.dungeon.wall_diagonal` (revision 54) runs at 45°. The axis-aligned 0.25 m raster represents it as **31 boxes**
forming a staircase about 1.1 m wide around a wall whose body is 0.5 m thick:

- a body stops up to about 0.3 m short of the visible face;
- anything sliding along it (MOTOR's controller, PATHS) snags on 31 steps: stair-step jitter.

The skewed Hex bridges (revision 34) had the same problem; there the asset was turned instead.

## Contract (ASSET_FORMAT §5)

A new collider **shape** `obb`, upright (it turns about +Y only):

```json
{"role": "wall", "shape": "obb", "center": [0.0, 2.0, 0.0], "half": [2.83, 2.0, 0.25], "axis_x": [0.70710677, -0.70710677]}
```

| Field | Meaning |
|---|---|
| `center` | box centre, asset frame, metres |
| `half` | half-extents along the box's own axes before the turn (x = along the wall, y = up, z = across) |
| `axis_x` | the box's local +x in asset space as `[x, z]`: a unit vector, written once by the pipeline at float32. Local +z
  is `[−axis_x[1], axis_x[0]]` (x × y in the right-handed glTF frame, +y up). No angle is stored (D4: readers use only
  + − ×, so C# and TS give identical bytes, D7); a DUNGN quarter turn (+90° about +Y) maps `[a, b]` to `[b, −a]` exactly |
| `role` | any existing role (`wall`, `floor`, `door`, `obstacle`): roles apply to OBBs exactly as to boxes (a `door`
  OBB is how a diagonal secret door would come) |

Rules:

1. **Only upright boxes.** No pitch or roll: walls and floors stay level, so 2D footprint maths is enough for the
   rasters.
2. **Fallback kept.** A descriptor carrying any `obb` also carries `colliders_aabb`: the full axis-aligned set from
   the structure raster, as today. A consumer that cannot read `obb` uses `colliders_aabb` when present, else
   `colliders`. Existing pieces are unchanged and carry no `colliders_aabb`.
3. **Readers.** TS and C# readers parse `obb` (`half`, `axis_x`) in the same revision, with the same asymmetric
   3-4-5 test of the convention (D12): `axis_x = [0.6, 0.8]`, local point (2, 0, 1) from the centre lands at world
   (x, z) offset (0.4, 2.2); the world point maps back to local (2, 1). The readers pass `shape` through: a consumer
   that meets a shape it does not handle must take `colliders_aabb` (or fail), never skip the collider.
4. **Build gates apply to the OBB set.** The walk contract checks and `closed_gaps` run on the rasterised OBBs. A new
   check: the OBBs must cover the mesh's wall body within 0.1 m (every mesh vertex under 4 m and inside the
   piece's length lies within an OBB inflated by 0.1 m), and leave the free side of the cell free.

## First user: the diagonal wall

Three OBBs mirroring the straight wall's own profile (core, plinth band, cornice band), 2.83 m half-length along the
diagonal; the pillar covers the ends:

| Role | half (x, y, z) | centre y | Matches on the straight wall |
|---|---|---|---|
| `wall` | 2.83, 2.0, 0.25 | 2.0 | core box, \|z\| ≤ 0.25, full height |
| `wall` | 2.83, 0.19, 0.5 | 0.19 | plinth band, 0–0.38 m |
| `wall` | 2.83, 0.34, 0.5 | 3.66 | cornice band, 3.32–4 m |

All three have `axis_x: [0.70710677, -0.70710677]` (the derive's +45° turn: +x goes to (0.707, −0.707)).
`colliders_aabb` keeps the 31-box raster.

## DUNGN's walk raster

Rasterise the OBB footprint into the walk cells: a cell is blocked where the OBB's footprint (a rotated rectangle)
overlaps the cell's **interior** at body height. The overlap is strict: a footprint edge lying exactly on a cell boundary
does not block (the same as DUNGN's AABB test today). That is the AABB test with the corners rotated first.

## Open questions

- MOTOR capsule-vs-OBB contact: not now (MOTOR does not exist yet); both sets ship, MOTOR picks later.
- Hex bridge retrofit: not proposed; only if one of their colliders is shown to be wrong.
