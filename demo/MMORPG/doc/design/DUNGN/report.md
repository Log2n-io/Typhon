# DUNGN — prototype report

**Owner:** `mmo-dungn` — [session](https://claude.ai/code/session_01UCUesvRrAUdaERQwoKWDFo)
**Date:** 2026-11-06
**Status:** In progress — M0–M4 done, M3 (real kit) in progress, M5 (measurements + verdict) pending.

> Question ([prototypes.md §3](../0MAIN/prototypes.md)): can the Dungeon Pack (283 pieces, 4 m grid) be assembled
> procedurally into varied, coherent, walkable dungeons with no visual gaps? Design: [README.md](README.md).
> This report collects the evidence as it lands; the verdict is written at M5.

---

## 1. The kit as DUNGN sees it (catalogue 14–16, A3 tile block)

`dungn kit --catalogue <dir|url>` lists, per theme and slot, every piece DUNGN can place. Summary:

| Slot | keep | mine (extra) | quarters |
|---|---|---|---|
| Cell floor (1 cell) | `floor_tile_large` (+ rocks) | `floor_dirt_large` (+ rocky) | `floor_wood_large` (+ dark) |
| Wall, full / half | `wall`, `wall_half`, `wall_half_endcap` + 11 deco variants (inset, shelves, pillar, closed window) | `wall_scaffold` variants | as keep |
| Door / gate / window / arch | `wall_doorway` / `wall_gated` / 3 windows / `wall_arched` | scaffold doorway, window, open arch | as keep |
| Secret (wall-looking) | `wall_cracked` | | |
| Joints (corner / T / cross) | `wall_corner`, `wall_corner_gated`, `wall_tsplit`, `wall_crossing` | `wall_corner_scaffold` | as keep |
| Free pillar (vertex) | `pillar`, `pillar_decorated` | | |
| Stairs (one cell, one level) | `stairs_narrow` | | |

Choices DUNGN made on top of A3 (all in `CatalogueTileSource`):
- Canonical pieces carry the look (weight 1), variants season it (0.3, broken / decorated 0.1); floor variants 0.08,
  because a variant floor covers a whole 4 m cell and rocks everywhere read as strewn.
- `*_sloped` walls are excluded: their sloped tops do not match the flat-topped kit around them.
- Stairs: only one-cell-wide ramps (`stairs_narrow`). `stairs` / `stairs_long` / `stairs_wide` have rails reaching into
  the side walls (`side_overlap_m` > 0); `stairs_modular_center` is 2 m wide and needs its side pieces (a composite
  DUNGN does not assemble yet).

## 2. Room shapes and the kit

- Templates: rectangle, L, T, cross, pillared hall (a ≥ 5 × 5 rectangle with free-standing pillars on interior
  vertices two cells in). All are polyominoes on the 4 m grid, built from the same edge / vertex pieces, so the kit
  covers them — and the coverage check (every slot has a matching tile, `placement-gap` otherwise) proves it on every
  seed.
- **Octagon / circular rooms: dropped.** Catalogue query (16): the 108 tile pieces use exactly four half-edge
  directions (`±x`, `±z`); no 45° wall exists. The only "diagonal" id, `floor_foundation_diagonal_corner`, is a raised
  floor corner, not a wall. Diagonal walls are a kit gap (§5).
- Room-shape histogram, 1 000 seeds per preset (placeholder run, layout identical with the kit):

| Preset | rect | L | T | cross | hall | corridor | stair | pillars |
|---|---|---|---|---|---|---|---|---|
| small | 5 710 | 542 | 431 | 380 | 539 | 5 161 | — | 2 156 |
| medium | 12 259 | 1 687 | 1 278 | 831 | 524 | 12 454 | 1 020 | 2 096 |
| large | 21 220 | 3 358 | 2 466 | 1 500 | 551 | 22 954 | 2 990 | 2 204 |

  (Corridors include the graph's corridor rooms and the connecting corridors the layout adds.)

## 3. Checks on the real kit (M3)

`dungn batch --tiles kit` (catalogue 14), 100 seeds × small / medium / large, keep: **0 failing** — 0 connector
mismatches, 0 slot overlaps, 0 gaps (half-edges, cells, joints, pillars), 0 placement gaps (unbuildable slots), 0 walk /
door / pocket / marker / link failures, 0 dressing failures, 0 AABB overlaps. *(1 000-seed run per preset: pending, after
the gate window.)*

What the real geometry taught the checks:
- **AABB overlap (§3.4) needed a layer rule.** One AABB per piece cannot describe an L- or T-shaped joint: its box
  also covers the floor square between the arms, so comparing joints with floors flagged every corner (≈ 1 000 false
  hits per 50 seeds). Decorated walls (`wall_pillar` 1.5 m deep, `wall_shelves` 1.37 m, `wall_cracked` 1.26 m) have
  their bulge mid-edge but an AABB spanning the whole length, which flagged perpendicular junctions. The check now
  compares cells with cells and edge pieces of the same axis; joints and pillars are validated exactly by the
  half-edge / vertex rules. It still catches what it is for: a wrong anchor or offset (a stair off by 2 m overlaps the
  next floor).
- **Float32 tolerance in the dressing check.** A keg's 2.0 m footprint fills exactly 4 walk cells; float32 positions
  (~4 µm error at 100 m) made the independent check see a spill into a wall cell. Tolerance is now 1 mm.

## 4. Rendering the kit (viewer)

- GLBs load through ASSET's TS reader by catalogue version (pinned to the bundle's). Each asset is merged into one
  template mesh; every template shares ONE material — the pack's atlas (D21: one program, one texture). Measured on
  medium seed 4: 40 draw calls for 619 instances; large seed 7: 18 draw calls (level 0 framed) for 1 047 instances.
  Page CPU p50 ≈ 0.6 ms (single points, not D17 evidence — the series is M5).
- The pack's atlas material is non-metallic (metallic 0, roughness 0.45): no environment probe is needed.
- Two Babylon 9.26 pitfalls found and fixed (reported to `mmo-main` for the other sessions):
  1. A thin-instanced mesh keeps its template's bounding box unless `thinInstanceRefreshBoundingInfo()` is called:
     meshes were culled whenever their template origin was off-screen.
  2. `clone()` shares geometry and `thinInstanceSetBuffer('matrix')` stores the matrices on the geometry: the per-level
     clones of one asset all drew with the last level's buffer (pieces at another level's positions, nothing locally).
     Fix: `makeGeometryUnique()` per clone. Proven by A/B: a plain clone rendered at the spot where its thin-instanced
     twin was invisible, with floating origin, back-face culling and frustum culling ruled out one by one.
- Joint close-ups: `img/m3-joints-sheet.png` (corner, T, half wall, door, gate, stairs; cross, pillar, secret, arch
  pending). Corners, T junctions and half walls meet with no visible gap.

## 5. Missing pieces (kit gaps) — first list

| Gap | Effect today | Priority | Proposed builder script (`mm.*`) |
|---|---|---|---|
| Door leaf (openable) | Doors are open doorways; locks are portcullis gates | High | `mm.dungeon.door_wood` / `door_iron` hinged on `wall_doorway`'s opening |
| Secret door | A plain `wall_cracked` marks the passage | Medium | a wall variant with a pivot panel, same covers as `wall` |
| Diagonal (45°) walls | No octagon / round rooms | Low | 45° wall + 135° joint pieces |
| Cave walls | No cave theme (dirt floors + rocks only) | Medium | rock wall set on the same half-edge grid |
| Crypt furniture (coffin, sarcophagus, altar) | No crypt theme | Medium | prop set, `theme:crypt` |
| Ceiling variants | One `ceiling_tile` | Low | ceiling with beams, broken ceiling |
| Pit / chasm edge | No hazard cells | Low | floor-edge pieces on the cell grid |
| Mine theme lacks banners, beds, bookcases, tables | Mine rooms of those roles get fewer props | Low | tag existing props `theme:mine` where they fit |
| Composite modular stairs | Only `stairs_narrow` is used | Low | DUNGN-side: assemble modular left / centre / right |

## 6. Pending for the verdict (M5)

- 1 000-seed kit batches per preset and theme; the AABB check's non-vacuous test (shifted anchor).
- D17 / D21 series in perf windows: generation time vs rooms (and attempts); walk cost (first / third person) vs size
  and vs lights (off, 0, 4, 8, 16); draws and state changes vs size; merged static structure vs instancing.
- Joint close-ups for cross, pillar, secret, arch; visual check of thick decorated walls at junctions.
