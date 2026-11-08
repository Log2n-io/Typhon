# DUNGN — dungeon generator (prototype)

**Owner:** `mmo-dungn` — [session](https://claude.ai/code/session_01UCUesvRrAUdaERQwoKWDFo), coordinated by `mmo-main`
**Date:** 2026-11-06
**Status:** ⏸️ paused again after the MOTOR fixes (2026-11-07, all ✅, see Resume item 5); before that ⏸️ paused by Loïc, re-prioritisation (2026-11-07), during V1: see **Resume here** below. Before that: approved by `mmo-main` (2026-11-06) with review notes 1–4 folded in; milestones in §8; M0–M5 done (2026-11-06; evidence and verdict in [report.md](report.md)); S1–S4 done; V1 changes 1–4 done (§8, V1 row). Uncommitted.

**Resume here (paused 2026-11-07)**
1. Big-hall light regression: the torch-coverage rule gives a 30-cell hall more torches than the 8-light pool, so the far wall reads darker than before change 4 ([v1-6-dress-keep](img/v1-6-dress-keep.png)); the facing bias did not fix it; a 12-light pool rendered black (shader light limit, not investigated).
2. Adopt catalogue 70 (rev 56): flames emissive through `_FLAGS` (`applyFlagsShading` / `FlagsMaterialPlugin`; retire the flame sprites), `light.pos` = flame centre (`estimated: false`), scaffold torches lose `light` (place `kk.dungeon.torch_lit` on them), `rocks_small` tagged `theme:keep` / `theme:quarters`, then drop the `NeutralProps` exception in `CatalogueTileSource`.
3. Stair rooms (a stair's top and bottom rooms) are undressed by design: no props, no torches.
4. Next V1 steps: none left in the V1 scope (cave theme, walk-height shots, torch light, contact shade, dressing, fog all done); change 4 awaits `mmo-main`'s verdict.
5. Headroom from MOTOR's soak: around stairs and pits the upper level's floor slab leaves 1.85 m, less than MOTOR's 1.9 m body; raise the clearance or keep bodies out of those cells (MOTOR adds a guard meanwhile). Also review MOTOR's DUNGN-side walk-flood disagreements, list from `mmo-main`. MOTOR cross-check (2026-11-07): MOTOR reaches 97.2 % of DUNGN-walkable. 14 120 cells are islands cut off by passages narrower than the 0.7 m body that the 0.5 m raster calls open. Fix the walk rule to body clearance (0.35 m radius), and stop dressing and torch placement from narrowing passages below 0.7 m. Main culprits: wall_half / wall_tsplit gaps, chair+wall_corner, box_large+chair, bed+table. Low dressing tops are body-walkable in MOTOR (13 194 cells): PATHS should use MOTOR's probe, not walk.bin, for walkability. Stair-top landing: a wall_gated sill (0.38 m) placed directly at a stair top becomes a ≈0.73 m step from the 45° ramp, which is one-way for MOTOR (seeds 5017, 5044, 5046). Extend the stair landing rule (today only at stair feet) to stair tops: a flat landing cell between a stair top and any door or gate.
   - MOTOR fixes (2026-11-07, generator 0.6.4, catalogue 73), as items close: ✅ walk rule on body clearance (`BodyClearance`: a cell is walkable iff a body centre, a disc of r 0.35 m in free cells, stands inside it; applied after props; sealed nooks < 4 m² with no door / stair cell dropped); ✅ placement: the dresser's room flood uses the same rule, so props and wall shelves never leave a sub-0.7 m passage; ✅ stair-top landing: a gated stair always gets a corridor cell before its top (only `wall_gated` has a sill), the top keeps a sill-free door; ✅ catalogue 73 adopted (torch_mounted without colliders, ceiling lids), `NeutralProps` dropped (rocks_small carries keep / mine / quarters; cave gets no rubble until ASSET tags one); kit gate 3 600 dungeons 0 failing, 139 tests; ✅ pinch links: a 4-adjacency is a passage only if a body centre fits on the shared edge (`BodyClearance.Passable`; dresser flood and walk.bin); ✅ `mmo-motor` cross-check (seeds 5000–5099, catalogue 73, `MOTOR/reports/crosscheck-dungn065.csv`): MOTOR reaches all 1 064 065 DUNGN-walkable cells; island closed / tiny 0, clearance 0, one-way 0, wall_half 0; soak 0 under ground / in solids / falls. Open: the 1.85 m headroom under slabs (MOTOR guard), low-top cells (walk.bin is floor-only by design: PATHS uses MOTOR's probe).
6. Adopt catalogue 74: rocks_small tagged theme:cave, so cave broken ceilings get rubble.
7. R7 (Loïc's top priority, 2026-11-08): T1 must be < 2 s; today 140 tests take 1 m 43 s. Move corpus and gate runs (multi-dungeon batches) to Slow, keep pure unit tests on tiny layouts in T1.

**Depends on:** ASSET (catalogue + C# reader, through DUNGN's own tile-query interface; tile metadata = ASSET A3).
**Consumed by (later):** RENDR, PATHS, MOTOR, QUEST (`IDungeonFactory`), SPAWN, SHARD through the bundle format.

> Prototype brief: [`prototypes.md` §3](../0MAIN/prototypes.md). Question: **can the Dungeon Pack (283 pieces, 4 m grid)
> be assembled procedurally into varied, coherent, walkable dungeons with no visual gaps?** The generator is C# from day
> one and survives into the real module; the viewer is throwaway (RENDR takes over).

---

## 1. Constraints taken as given

| Source | Constraint |
|---|---|
| R3 | Generator runs in C# only; the client renders the baked bundle, never regenerates |
| R5, R7 | No mutable statics; T1 suite < 2 s, no Typhon, no world |
| D4/D5 | Positions computed in double; bulk data local to a double origin. Grid positions are integers (exact) |
| D6, D12 | Viewer: `useLargeWorldRendering`, right-handed scene, glTF data verbatim |
| D15 | KayKit 1:1: the pack is at character scale, so the 4 m grid is used as shipped |
| D16 | +Y up, right-handed. No heading in the bundle except asset yaw (quarter turns about +Y, glTF frame) |
| prototypes §1 | Assets only through the ASSET catalogue/readers; a missing field is a request to ASSET via `mmo-main` |

## 2. What the pack is (survey of catalogue 5, `pack:dungeon`, 283 assets)

Measured from catalogue bounds (`asset serve` :5300); the wall convention is verified from geometry (§2.1) and
visually in M3 (close-up screenshots of every joint case).

| Family | Count | Pieces (examples) | Grid role |
|---|---|---|---|
| Floors | 27 | `floor_tile_large` 4×4, `floor_tile_small*` 2×2, `floor_wood_*`, `floor_dirt_*`, grates, spikes, `floor_tile_extralarge_grates` 8×8 | **cell** (origin = cell centre, top ≈ y 0) |
| Walls | 40 | `wall`, `_doorway`, `_gated`, `_arched`, `_window_*`, `_inset_*`, `_broken`, `_cracked`, `_scaffold` (all 4 × 4 × 1, z ∈ [−0.5, 0.5]) | **edge** (origin = edge midpoint) |
| Wall joints | 10 | `wall_corner` (L of two 2 m arms), `_tsplit` (3 arms), `_crossing` (4 arms), `_endcap`, `_half*` (one 2 m arm), `_corner_small` (1 m arms, 2 m grid) | **vertex** (verified, §2.1) |
| Multi-cell | 6 | `wall_doorway_tsplit` 8 m, `wall_doorway_sides` 5×4, `floor_tile_extralarge_*` 8×8 | footprint > 1 |
| Stairs | 15 | `stairs` 4 deep / 4 rise (5.1 incl. rail), `stairs_long` 8 deep, modular left/centre/right, `stairs_walled`, `stairs_wood` | **cell, spans 2 levels** |
| Ceiling | 1 | `ceiling_tile` 4×4 | cell |
| Structure props | ~25 | `pillar` 1.5×4, `column`, `post`, scaffold set, barriers, bars, `rubble_*` | vertex / cell / edge |
| Dressing | ~100 | furniture (tables, beds, benches, bookcases, bar), storage (barrels, crates, kegs, trunks), loot (chests, coins, mimic), light (torches, candles), mine (pickaxes, gold rocks, buckets) | free placement inside a cell |
| Banners | 55 | 1.5 × 3.2, wall-mounted | edge (mount) |

### 2.1 Wall convention: half-edges (verified 2026-11-06)

Measured by rasterising each GLB's triangles onto the floor plane (0.25 m bins, catalogue 5 bytes from :5300):

| Piece | Origin | Floor-plan footprint |
|---|---|---|
| `wall`, `wall_doorway`, `wall_gated`, windows… | edge midpoint | x ∈ [−2, 2], z ∈ [−0.5, 0.5]: both half-edges of one edge |
| `wall_half` / `wall_half_endcap` | edge midpoint | x ∈ [0, 2] / [−2, 0]: one half-edge |
| `wall_corner` (+ `_gated`, `_scaffold`) | **vertex** | arm x ∈ [−2, 0.5] + arm z ∈ [0.5, 2] (1 m thick): two half-edges, outer corner square filled |
| `wall_tsplit` | **vertex** | bar x ∈ [−2, 2] + stem z ∈ [0.5, 2]: three half-edges |
| `wall_crossing` | **vertex** | four half-edges |
| `wall_pillar` | edge midpoint or vertex | straight wall with a 1.5 m pillar at its centre |
| `pillar` | vertex | 1.5 × 1.5 |

So **the unit of wall placement is the half-edge (2 m)**. Joint pieces sit on vertices and own the half-edges of their
arms; full pieces own both halves of an edge; half pieces fill a single leftover half. Placement rule (§3.4):
1. Vertex mask = 4 bits from the incident **wall-class** edges only. Openings (door, gate, window, arch) are
   full-edge pieces and never part of a joint.
2. Corner / T / cross masks get the joint piece, which claims its arms' half-edges.
3. An edge with both halves free gets a full piece; with one half claimed, a `wall_half*` on the other; with both
   claimed (a 1-cell run between two joints), nothing.
4. Straight masks need no piece (full walls end flush at the vertex). An opening meeting a perpendicular wall ends
   inside that wall's thickness: a declared 0.5 m joint overlap, invisible.

Consequences:
- **Level height = 4 m** (walls 4 m, `stairs_modular_center` rises 4.0 over 4 m). Stairs climb exactly one level in one or
  two cells.
- Because the kit is an edge kit, **connectors live on edges and vertices**, not on room-sized tiles. Wave Function
  Collapse is not needed: once the layout fixes every edge's state, each slot's piece is a local lookup (§3.4).
- First gaps (full list in the report): **no door leaf** (openings and gates only), **no secret-door piece**, **no
  cave walls** (dirt floors + rocks only), **no crypt furniture** (coffin, sarcophagus, altar), **one ceiling tile**,
  **no pit / chasm edge**. Themes available as shipped: *keep* (stone, wood), *mine* (dirt, scaffold, gold),
  *quarters* (beds, bar, kitchen).

## 3. Generation pipeline

Six stages, each a pure function `(input, params, stage stream) → output`, timed, shown as an overlay in the viewer.

**Determinism:** `(seed, params, generator version, catalogue version)` → identical bundle bytes (sha256 tested across
two runs and serial vs parallel batch). A dungeon is generated by one thread; each stage draws from its own RNG stream
`hash(seed, stage id, attempt)`, so a change in one stage's draw count never shifts another stage. Batch runs (100
seeds) parallelise across dungeons. No `Math.Sin`/`Pow`: geometry is integer grid arithmetic. Hash and RNG live in
`Mmorpg.Dungn/Core` until KERNL exists.

### 3.1 Mission graph

Graph-first, as in cyclic dungeon generation (Dormans; *Unexplored*), reduced to a small rewrite grammar:

1. **Main path:** `entrance → n rooms → boss → exit`; `n` from the size preset.
2. **Cycles:** with probability `pLoop` per eligible segment, add a parallel branch that rejoins the path (alternative
   route) or a **one-way shortcut** from late to early (opened from the far side).
3. **Locks and keys:** pick a path edge, make it a lock; put its key in a branch that is **reachable before the lock**
   (the key's node must be in the region reachable from the entrance with that lock closed). Nested locks allowed up to
   `maxLocks`.
4. **Side rooms:** treasure, storage, guard rooms as leaves; one **secret** room hung off a leaf.
5. **Roles:** every node gets a role (entrance, corridor, guard, storage, quarters, library, treasure, shrine, boss,
   exit, secret) that drives template size and dressing.

**Validation (automatic, part of every generation):** a key-collecting reachability simulation. Start at the entrance
with no keys, flood through open edges, pick up keys, repeat until fixed point. It must visit every node except the
secret one (reached through its secret edge) and collect every key before crossing its lock.

### 3.2 Spatial layout

Rooms are **polyominoes of 4 m cells** from a template set: rectangles 2×2…8×8, L, T, cross, hall with pillars,
circular-ish (octagon), and **corridor** templates (straight or L, 1 cell wide, length 1…k). Every graph edge becomes a
door on a shared wall or a corridor between two doors.

Algorithm: **chain decomposition + incremental placement with backtracking**, the method of Ma et al. (2014) as made
practical in *Edgar* (Nepožitek):
1. Split the graph into chains: cycles first (shortest first), then tree branches, in a total order.
2. Place chain by chain. Each room tries templates × quarter-turn rotations × positions sampled from the
   *configuration space* (positions where it touches its placed neighbour with a door-capable shared wall of ≥ 1 cell,
   or a corridor fits) and never overlaps.
3. A cycle is closed when its last room can touch both ends. If it cannot, a **corridor is routed by A\*** on the free
   grid between the two door candidates. Each corridor bend costs extra and the route must keep a 1-cell clearance.
4. Failure → backtrack within the chain (bounded), then re-roll the chain with `attempt + 1`. After `maxAttempts`, an
   **optional** loop is dropped and logged. Required structure (main path, locks, keys) is never dropped.

**As built (M2), measured choices** (`dungn batch`, 1 000 seeds per preset):
- **Placement order is breadth-first over the parent tree**, not id order. Id order placed side rooms last, next to
  parents already walled in: 0.5 % of large layouts failed after 30 attempts. Breadth-first: 0 failures in 3 000.
- **A loop closes as soon as both its rooms exist**, before rooms placed later wall either end in. Closing all loops
  at the end dropped 16–18 % of medium/large loops; eager closure drops 0 / 2.5 / 7.1 % (small / medium / large).
- **Loops stay on one level** (the graph only joins main nodes of the same level segment), so every loop corridor is
  routed on one level and stairs stay on the main path.
- A child tries 160 positions: the first half with corridors of 0–3 cells, the second with 2–6 cells to escape a
  crowded neighbourhood. A* searches the two rooms' box grown by 12 cells (6 cells dropped more loops; 24 gained
  nothing).
- A one-way shortcut is a plain door in the geometry; gameplay enforces the direction (QUEST/MOTOR later).
- **Deviations from the method above** (recorded at the 2026-11-06 code review): no chain decomposition or in-chain
  backtracking — a failing child re-rolls the whole layout (`attempt + 1`, ≤ 30; mean 1.02–1.76 attempts measured);
  the corridor search is Dijkstra (bend-penalised) without the 1-cell clearance; templates are rectangles and L shapes
  only (no T / cross / octagon); stairs are 1 × 1 (no `stairs_long` 1 × 2). Each is enough for the acceptance criteria
  measured so far; revisit only if M3/M5 variety asks for it.

**Levels:** each node gets a level in the progress order (`levels` parameter; deeper = later). An edge between two
levels becomes a **stair room** template (1×1 cells with `stairs`, or 1×2 with `stairs_long`, or a walled stair hall)
that occupies the cells of both levels. Its top and bottom openings are its connectors. Levels are stacked at
y = −4 m · level.

### 3.3 Rasterisation

The layout is rasterised into one grid per level. There are three slot spaces:

- **Cell:** `empty | floor(room id, floor kind) | stair(part) | void-under-stair`.
- **Edge** (stored once, so both sides share it): `none` (inside a room or outside), `wall`, `door` (open passage),
  `lock(id)` (gate), `secret`, `window` (wall that can be seen through, with no passage), `arch` (open passage that is
  wider or decorative).
- **Vertex:** derived from its 4 incident edges as a 4-bit mask: none, end, straight, corner, T or cross.

An edge between a floor and an `empty` cell is always `wall`. That rule alone guarantees a closed hull.

### 3.4 Tile placement

Each slot is resolved by a lookup in the tile source (§5):

- **Cell:** a floor piece by theme and room role. Large rooms prefer `floor_tile_large`; 8×8 pieces fill aligned
  2×2 blocks when their cells are free. Ceilings are a separate layer, hidden in the map view. **No ceiling piece
  under a cell that has a floor directly above** (level k's ceiling plane is level k−1's floor plane: same height,
  z-fighting and double geometry); the upper floor's underside closes the room.
- **Edge:** a wall piece whose connector type equals the edge state. Orientation rule:
  - **two-sided pieces** (plain, doorway, gated, arched, window) take either of their two rotations, picked by hash;
  - **one-sided pieces** (`inset*`, `shelves`, `scaffold*`, `faces` ≠ both) go only on room | empty edges, front
    (+Z) towards the room. Between two rooms they are allowed only when the edge is assigned to the room that owns
    the decoration (its dressing recipe asked for it), front towards that room.
  Plain walls are varied (`inset`, `shelves`, `window_closed`, `broken`) by weighted hash under per-room caps.
- **Vertex:** a joint piece whose incident mask matches the vertex mask under one of its allowed rotations. Joints
  are resolved **before** edges: they claim half-edges, and edges fill what is left (§2.1 rule).
- **Multi-cell pieces** claim their whole footprint first, larger pieces before smaller ones.

**Coherence checks (automatic):**
- **Connector mismatch:** every connector a placed piece declares equals the slot state of the layout, and every
  non-`none` slot is covered by exactly one piece.
- **Overlap:** no two pieces claim the same slot. In addition, render AABBs are tested pairwise, minus the joint
  overlaps the pieces declare (walls meet corners), with a 1 cm tolerance. Across levels: no ceiling piece of level k
  in a cell whose level k−1 cell holds a floor or stair piece.
- **Gaps:** every floor/empty boundary edge carries a wall piece and every vertex with ≥ 1 incident wall carries a joint
  piece or is covered by the declared extent of its walls.

### 3.5 Dressing

Per room role, a **recipe** (data, CODEX later): wall-aligned items (bookcases, shelves, beds, wall-mounted torches and
banners at a mount height), centre groups (tables with chairs), clutter (barrels, crates, candles), and one focal piece
(the chest in the treasure room, a throne or pillar ring in the boss room). Placement happens inside cells on a 0.5 m
sub-grid, rotated to face into the room, with a clearance:
- door cells and their inner neighbour stay clear;
- after dressing, the walk grid (§3.6) must still connect every door of the room, or the item is removed (checked).

**As built (M4):**
- **No pocket rule:** after each item, a flood from a door opening must reach every door opening and every free walkable
  cell of the room, or the item is undone. Joining the doors alone let a single-door room hide a pocket behind props
  (4 of 3 000 seeds failed the walk check on it).
- Door zone = the 2 m opening plus 2 m in front of it on both sides; independent checks recompute every footprint
  from the pieces: `prop-overlap`, `prop-in-wall`, `door-clearance`, plus `door-blocked` in the walk check.
- Wall mounts (torches, banners, shields) sit at the wall face, front into the room, and never block the walk grid.
  Mount heights and light offsets are placeholders behind `ITileSource` until A3's `mount` / `light`.
- **Compactness** (parameter, 0–1): corridor lengths capped at round(3·(1−c)), best of 1 + 15·c fitting positions by
  bounding-box growth, a bonus for touching a pending loop partner (direct door), and tightness decaying to loose over
  retries 4–12 so a crowded seed still lays out. 0 reproduces the loose layout bit for bit.

- As built: torches on ~1 wall edge in 3 (hash per edge, not strict 8 m spacing); candles stand free in libraries and
  shrines (not on tables); the door zone is the opening plus 2 m in front of it past the 0.5 m wall strip.

Lights: torches every ~8 m of wall, plus candles on tables. The bundle stores emitter positions. The viewer lights the
nearest N, because Babylon limits lights per material. The M5 report records emitters per dungeon, N, and the fps
cost of N (0, 4, 8, 16): the real game's lighting strategy is decided from those numbers.

### 3.6 Markers and walk grid

- **Markers:** `entrance`, `exit`, `spawn(slot, role, tier)` (number by room size and role, never in door cells),
  `loot(tier)` (chests, mimic chance), `encounter(trigger volume)` (room AABB, or a boss arena), `key(id)`,
  `lock(id)`, `secret`. The tier increases along the progress order.
- **Walk grid** for PATHS: 0.5 m resolution (8 × 8 per cell) per level. Each walk cell holds a walkable bit, a
  door/stair/hazard flag and the floor height. It is rasterised from slot states: a wall blocks 0.5 m on each side of
  its edge, a prop blocks its footprint. Once ASSET publishes collider roles, the rasterisation reads the colliders
  instead (§5).
- **Level links:** levels connect **only** through explicit links (§4.3). Each stair is a link with an id: its bottom
  landing walk cells on level a ↔ its top landing walk cells on level b, plus the stair's own walk cells (heights
  ramping) listed in both levels' grids with the same link id. Nothing else crosses levels.
- **Check:** flood fill from the entrance with the key simulation reaches every room's cells, crossing levels through
  links only: the room-graph reachability is proven on the geometry, not only on the graph.
- **As built:** a link holds the upper landing (the 2 m strip in front of the upper door) and the ramp's top row (inset
  one walk cell from the rise wall); the per-level sparse cell → link list of §4.3 is written as empty (count 0). The
  walk check runs after markers: it floods from the entrance marker and must reach every gameplay marker and every
  walkable cell of a reached room (`walk-pocket`), and it verifies each link against the layout (`bad-link`).

## 4. Bundle format

Producer-owned contract, versioned like ASSET and TERRA: `schema` is the breaking-change number and unknown fields are
ignored. Binary data is little-endian. The library holds a C# writer and reader; the viewer has a TS reader (a decoder,
not a twin). A dungeon is small, so one bundle is one folder:

```
<bundle>/
  dungeon.json     manifest
  tiles.bin        placed pieces
  walk.bin         walk grid, one section per level
```

### 4.1 `dungeon.json`

- **Identity:** `schema`, `generator_version`, `seed`, full `params`, `params_hash`, `catalogue_version`, `theme`.
- **Frame:** `cell_m` 4, `level_m` 4. `origin` (double) = the world position of vertex (0, 0) at level 0, in the
  dungeon's realm frame. Grid axis i → +X, j → +Z, level k → y = −4k.
- **Graph:** nodes (id, role, level, room id), edges (kind: door/lock/secret/one-way/stair, lock id), keys
  (id → node).
- **Rooms:** id, role, level, cell list (run-length rows), AABB.
- **Markers:** type, level, position (double, realm frame), yaw quarter turns, payload (tier, key id, volume).
- **Assets:** table index → asset id (+ revision), so the client fetches exactly that list (§7.1 streaming).
- **Lights:** position, radius, colour id.
- **No stats here:** per-stage time, attempts, loops dropped and check results go to `stats.json` beside the bundle
  (and the host response), because `dungeon.json` must be byte-identical for identical inputs.

### 4.2 `tiles.bin`

| Section | Content |
|---|---|
| Header | magic `DGTL`, schema u16, flags u16, level count u16, asset count u16, piece count u32, bytes u32 |
| Pieces | **grid pieces** (structure): asset u16, slot kind u8 (cell/edge-x/edge-z/vertex), rot u8 (quarter turns about +Y), i i16, j i16, level i8, flags u8 (ceiling layer, multi-cell anchor). 10 B, exact: world position = origin + slot anchor · 4 m |
| Free pieces | (dressing): asset u16, flags u8, rot u8 (or yaw u16), position 3 × f32 relative to `origin`, room id u16. ≈ 20 B |

### 4.3 `walk.bin`

- **Header:** magic `DGWK`, schema u16, level count u16, link count u16, resolution (walk cells per grid cell, 8).
- **Per level:** header (level, i0, j0, width, depth in 0.5 m cells), then per walk cell a u8 flags (walkable, door,
  stair, hazard, secret) and an i16 floor height in mm relative to the level base.
- **Links** (level connectivity for PATHS): per link `id u16, kind u8 (stair), level a i8, level b i8`, then the walk
  cells of the bottom landing (on a), the top landing (on b) and the ramp, each as `(level i8, x u16, z u16)`. A stair
  walk cell carries the link id in a sparse `(cell index u32, link id u16)` list per level, so a path query finds the
  link from either grid.
- A 40 × 40-cell level is 102 400 walk cells, ≈ 300 KB raw. It compresses well, and gzip on transport is enough for a
  prototype.

## 5. Tile-query interface (owned by DUNGN)

```csharp
public interface ITileSource
{
    // "edge pieces of theme keep whose connector is door, for a room of role guard"
    IReadOnlyList<TileChoice> Query(in TileQuery q);
}
public enum SlotKind : byte { Cell, Edge, Vertex, MultiCell, WallMount, Free }
public readonly record struct TileQuery(SlotKind Slot, ConnectorKey Connector, string Theme, string Role, string Use);
public readonly record struct TileChoice(string AssetId, byte RotationMask, double Weight, TileGeometry Geometry);
// TileGeometry: footprint (cells), anchor offset, connectors per boundary edge/level, joint extent, walk height, mount
```

- **`PlaceholderTileSource`** (M0–M3): one coloured box per slot kind and connector, with the measured KayKit
  dimensions of §2 (walls 4 × 4 × 1 on edges, floors 4 × 0.15 × 4, stairs 4 × 4 × 4). The whole pipeline and every
  check run on it before any real tile exists.
- **`CatalogueTileSource`** (M3, once A3 is published): reads the descriptors through **ASSET's C# reader**
  (`Mmorpg.Asset`). It maps theme/role/use to tag queries. There is no stopgap parser and no local tile table: a
  missing field is a request to ASSET.

### 5.1 Tile metadata needed from ASSET (the `tile` kind, A3)

| Field | Content | Why |
|---|---|---|
| `grid.cell_m`, `grid.level_m` | 4, 4 for the pack | Grid derived from data, not hard-coded |
| `tile.slot` | `cell` · `edge` · `vertex` · `multi` · `wall_mount` · `free` | The edge kit's three slot spaces (§3.3) |
| `tile.footprint` | `[w, d, levels]` in cells (multi-cell, stairs = `[1, 1, 2]` or `[1, 2, 2]`) | Claim slots, detect overlap |
| `tile.anchor` | Where the asset origin sits relative to its slot (cell centre, edge midpoint, vertex) + offset in m when it does not (`wall_half`, `wall_endcap`, scaffold pieces are offset 0.5 m) | Exact placement, no gaps |
| `tile.connectors[]` | Per boundary edge of the footprint: `{side, level, type}` with type ∈ `wall`, `door`, `gate`, `window`, `arch`, `open`, `stair_top`, `stair_bottom`; for vertex pieces the **incident mask** (4 bits) | Connector match, the core check |
| `tile.rotations` | Allowed quarter turns, or a symmetry class (`none`, `half`, `quarter`) | Avoid duplicate candidates; one-sided walls |
| `tile.faces` | Which side is the room interior for one-sided edge pieces (`inset`, `shelves`, scaffold) | Rotate decorative faces into the room |
| `tile.covers` | The **half-edges** a wall-class piece occupies, relative to its origin and rotation 0: full piece `[-x, +x]`, half `[+x]` or `[-x]`, corner `[-x, +z]`, T `[-x, +x, +z]`, cross all four; `opening: true` for full-edge-only pieces (door, gate, window, arch) | Half-edge claims (§2.1), the core of connector and overlap checks |
| `tile.joint_overlap_m` | Thickness overlap a piece may have with a perpendicular wall at a vertex (0.5 for the pack) | Exempt declared overlaps from the AABB check |
| `tile.walk` | Walk surface height (floors ≈ 0.05; stairs bottom/top, profile linear) and blocked footprint | Walk grid, until colliders exist |
| `tile.mount` | For wall-mounted pieces (banners, `torch_mounted`, shelves): mount height, depth from wall face | Dressing on walls |
| `light` | Emitter position + radius for lit pieces (`torch_lit`, `candle_lit`, scaffold torch) | Lights in the bundle |
| Tags | `theme:` (keep, mine, quarters), `use:` (structure, floor, wall, joint, stair, ceiling, dressing_wall, dressing_floor, dressing_table, clutter, loot, light), `class:` (floor_stone, floor_wood, floor_dirt, wall_plain, wall_deco, door, gate, …), variant grouping (`decorated` / `broken` siblings) | Theme and role queries without file names |
| Colliders with role (A2) | `wall`/`floor`/`ramp`/`obstacle` | Walk grid from geometry (M4+), MOTOR later |

## 6. Architecture

```
Mmorpg.Dungn (lib)   Graph/ (grammar, reachability)  Layout/ (templates, chains, A*)  Raster/  Tiles/ (ITileSource,
                     placement)  Dress/  Markers/  Walk/  Bundle/ (format, writer, reader)  Checks/  Core/ (hash, RNG)
Mmorpg.Dungn.Cli     dungn generate | batch --seeds 100 | verify | stats       (headless acceptance runs)
Mmorpg.Dungn.Host    ASP.NET Core :5320
web (Vite :5321)     viewer: renders, edits params, measures — never generates
```

### 6.1 Dev host API

| Endpoint | Does |
|---|---|
| `GET /params/schema` | Parameter records (ranges, defaults, stage) so viewer panels are generated |
| `POST /generate {seed, params}` | Runs the pipeline, returns `{bundleId, dungeon.json, checks}`; bundles cached (LRU) by `hash(seed, params, versions)` |
| `GET /bundles/{id}/tiles.bin`, `/walk.bin` | Binary sections |
| `POST /batch {seeds, params}` | The 100-seed acceptance run: per-seed checks + timings → `generated/batch/<ts>.json` |
| `POST /perf` | Viewer measurement runs (walk fps), saved for the report |

### 6.2 Viewer (web)

- **Stack:** Vite 8.3.0, TypeScript 6.0.3, Babylon 9.26.2, WebGL2, `useLargeWorldRendering`, `useRightHandedSystem`
  set before anything loads, `@mmorpg/asset` TS reader for GLBs from :5300.
- **URL = state:** `?seed=…&p=<base64url params>&cam=…&view=map|orbit|fp|tp`.
- **Views:** a top-down 2D map (canvas: cells, edges, rooms coloured by role, level selector); 3D orbit with level
  cut-away (upper levels and ceilings hidden); first-person and third-person walk. The walk cameras sample the walk
  grid (height, blocking), as the viewer's own controller and not MOTOR.
- **Overlays:** mission graph (nodes on room centres, edges by kind, lock/key pairs), connectors (colour per edge
  type), vertex masks, markers, walk grid, check failures (highlighted in red with a list).
- **Rendering:** one thin-instance mesh per asset per level (≈ 150 unique assets ⇒ ≈ 150 draw calls per level, to be
  measured). Torches are emissive, with the nearest N as real point lights.
- **Perf panel:** fps, frame ms p50/p95/p99, draw calls, active meshes, triangles, instances, GPU memory (own
  accounting), JS heap. **Walk benchmark:** a scripted first-person path through the main path, posted to the host.

## 7. Project layout

```
demo/MMORPG/DUNGN/
  .gitignore                bin/ obj/ node_modules/ dist/ generated/
  Dungn.slnx                own solution until mmo-main adds it to Mmorpg.slnx
  src/
    Mmorpg.Dungn/           (§6)
    Mmorpg.Dungn.Cli/
    Mmorpg.Dungn.Host/
    Mmorpg.Dungn.Tests/     NUnit. T1 < 2 s: grammar, reachability, layout on small graphs, raster rules, connector
                            lookup, bundle round trip, determinism of one seed. The 100-seed batch = T2 ([Category("Slow")])
  web/
    package.json            "@mmorpg/asset": "file:../../ASSET/reader-ts"
    src/  main.ts  bundle/ (TS reader)  render/  views/ (map2d, orbit, walk)  overlays/  editor/ (panels, url)  perf/  bench/
```

Evidence: `doc/design/DUNGN/report.md` + `img/`.

## 8. Milestones

Each one ends with a report to `mmo-main` (AC evidence, numbers, open points). Times are measured on the 7950X.

| # | Deliverable | Acceptance criteria (measurable) | Status |
|---|---|---|---|
| **M0** Skeleton | Projects, `.gitignore`, host, viewer shell, perf panel, URL state, a fixed 3-room bundle drawn as boxes | `dotnet build` + `npm run build` clean; the viewer draws the fixed bundle in map and orbit views; every perf panel field is live; reloading a shared URL restores seed, params and camera; bundle write → read round trip is byte-identical (T1) | ✅ M0: skeleton, fixed 3-room bundle, byte-identical round trip |
| **M1** Mission graph | Grammar, roles, locks/keys, loops, secret; graph overlay on the map | **1 000 seeds** × 3 size presets: 100 % pass the key-collecting reachability check (every node visited, every key before its lock); loop and lock counts within the preset's ranges (histogram in the report); same seed ⇒ identical graph (T1) | ✅ M1: 1 000 seeds × 3 presets, 100 % key-reachable, softlock/secret checks |
| **M2** Layout + raster (placeholders) | Templates, chain placement, A* loop closure, stairs/levels, rasterisation, placeholder pieces | **100 seeds** × presets (5-room, 15-room, 40-room, 3-level): **0 overlapping rooms**; geometric reachability (walk flood with keys) covers every room; layout success ≥ 99 % with the failures listed; optional loops dropped ≤ 10 % (counted); generation time p50/p95 per preset; determinism: two runs ⇒ identical sha256 | ✅ M2: 3 000 placeholder seeds, 0 failures (eager loop closure, compactness) |
| **M3** Tile placement | Edge/vertex/cell/multi-cell resolution; `CatalogueTileSource` on ASSET A3 descriptors; visual fit tests of the kit conventions | **100 seeds: 0 connector mismatches, 0 overlapping pieces (slots + AABB minus declared joints), 0 uncovered boundary edges or wall vertices**; screenshots of every joint case (corner, T, cross, end, door, gate, stairs top/bottom) close up with no visible gap; before A3 the same checks pass on `PlaceholderTileSource` | ✅ M3: 9 000 kit dungeons (3 presets × 3 themes, catalogue 19), 0 failures; 12 joint close-ups; arches, windows (room–room and room–corridor, `windows` parameter), layout-seed retry |
| **M4** Dressing, markers, walk grid, themes | Recipes per role, lights, markers, `walk.bin`, themes keep/mine/quarters | 100 seeds: walk-grid flood (with keys) from the entrance reaches every room after dressing; 0 props in door clearances; every room has its role's markers (spawn count in range, loot tier increasing along progress); theme switch changes the pieces but not the layout (same seed); `walk.bin` round trip | ✅ M4: recipes, lights, markers, walk.bin, 3 themes; no-pocket rule |
| **M5** Measure + verdict | 100-seed headless batch, walk benchmark, report | All of [prototypes.md §3](../0MAIN/prototypes.md) acceptance criteria in `report.md`: the four checks over 100 seeds; size range from 5 rooms to multi-level with screenshots; the **missing pieces** list with priority and proposed builder-script specs for ASSET; verdict. **Performance per D17**, always as a scaling series (fixed overhead + marginal cost per item, by linear fit) and never as one point: generation time vs room count (5, 15, 40 rooms, multi-level); walk cost in **headed** Chrome via `tools/perf-trace` (page CPU per frame around `scene.render()`, GPU time, missed vsyncs, CDP attribution of slow frames) vs dungeon size and vs light count (off, N = 0, 4, 8, 16), in first- and third-person | ✅ M5: verdict YES (report §7); gen 5.5 ms (large p50), render 0.5 ms CPU p50 / 0.1–0.33 ms GPU; merged structure = default path (pixel parity, −61 % draws, −17 % GPU, −0.3 ms CPU); lights budget 8 (GPU 0.146 ms + 0.02 ms/light) |
| **S1** Catalogue 44 stairs | Re-read the corrected stair `walk` blocks; the stair filter requires `walk.axis = -z`, 0 → level_m | No placeable stair climbs along x; regression test on the latest catalogue; 9 000 kit dungeons on cat 44 pass | ✅ S1: stairs_wall_left/right excluded (were a latent quarter-turn bug on cat 44, never used before) |
| **S2** Collider walk raster | `walk.bin` blocking and heights from the placed pieces' colliders (ASSET §5.6, D7: one truth for collision); the layout raster kept as a cross-check; door colliders as their own layer keyed to door records (edge slot → door id, lock id) | All checks green on the kit; layout-vs-collider disagreement reported per dungeon and held under a threshold by a test; doors in the manifest carry their collider boxes | ✅ S2: walk.bin from colliders since catalogue 50 (generator 0.5.0): 12 000 dungeons green; door layer in every door record; layout raster kept as cross-check (kit ≤ 4 %); step rule 0.25 m / sills 0.4 m; stair feet open onto landings |
| **S3** Rocks floor as obstacles | `floor_tile_large_rocks`: its rocks become obstacles in the collider raster | Placeable when its colliders cover its cell (coverage rule); test: dungeons using it pass every check and its rocks block the collider raster | ✅ S3: placeable (the "hole" was a DUNGN sampling artefact, corrected); floors must cover their cell with colliders; rocks are obstacles in the collider raster |
| **R2** Review of S1–S3 | High-effort review of the collider raster, flood step rules, door records, landing rule; fix the findings | Findings fixed with regression tests; 9 000 kit dungeons on catalogues 50 and 54 + 3 000 placeholder | ✅ R2: fixed: gate strip (whole edge both sides), stair–stair step ≤ 0.6 m, one-sided pieces between rooms only for arches, secret opening split only for pieces without a door collider (full-depth 2 m slab), upper-level walls over ramp tops, door cells out of the disagreement; pocket rule = body disc (§9.6); 21 000 dungeons green (kit on catalogues 50 and 54, placeholders) |
| **S4** Catalogues 64–69 | OBB colliders (rev 55) in the raster; `wall_secret` (swinging panel) as the secret door; chamfered room corners (`wall_diagonal` + pillars at the 135° joints); pits (2 × 2 hole, pit room one level down, open stair back up: mmo-main option (a)); ceiling layer with broken tiles (rubble below; light shaft or dark cap above) | Every new feature tested on both sides; gate on catalogue 69 + pinned 50 and 54 + placeholders, 0 failing | ✅ 132 tests. OBB: rotated footprint vs cell interior (strict), axis as a unit vector (no angles); on `wall_diagonal` the 3 obbs block the same 34 of 64 walk cells as the old 31-box staircase (sized to the 0.5 m raster), both free corners walkable — the gain is for collision, not walkability. Secret: `use:secret_door` is never an ordinary door; the real door supersedes the stopgap per theme. Chamfers (`chamfers` 0.3): only on free outer corners of real rooms ≥ 3 × 3, outer edges open, cut corner and wall band not walkable in both rasters, diagonals and their pillars validated by CoverageCheck (excluded from AabbCheck like vertex joints). Pits (`pits` 0.25): the pit-edge piece is solid rock 4 m deep, so one level down only the hole is open (both rasters; level-above floor colliders reaching > 1 m down are solid); the open stair's landing is a doorway (the flood enters links from Door cells); test: every walk cell under the hole is pit-room floor and the flood reaches the pit room — nobody who falls in is stuck; 2 × 2 pits use edge pieces only (the kit corner piece fits a cell touching a pit on two sides). Ceilings: a tile over every room cell with no room above, `layer: ceiling` in the manifest, shown only at walk height in the viewer; `broken_ceilings` 0.3: one per room, rubble placed first, shaft (colour-2 light 1.5 m above the hole) or cap half and half. Gate: 36 000 dungeons (kit 3 themes × 3 sizes × 1 000 on catalogues 69, 54, 50 + 9 000 placeholder), 0 failing; features off on 50/54 (no pieces). Generator 0.6.0 |
| **V1** Visual pass | Cave theme (catalogue 54 cave walls/joints, dirt floors); walk-height shots of every theme; torch placement/falloff in the 8-light budget, wall-base contact shade, dressing density/variety, corridor fog | Before/after shot pair per change | ⏸️ paused by Loïc, re-prioritisation (2026-11-07), after change 4; resumed 2026-11-07 after S4. ✅ cave theme (viewer: kit materials shared per look, atlas + UV transform, and the merged structure bucketed per material: the cave's forest atlas and colour variants no longer take the first template's texture). ✅ change 1, lighting ([keep](img/v1-1-light-keep.png), [cave](img/v1-1-light-cave.png), [shaft room](img/v1-1-light-shaft.png)): room-aware 8-light pool (other rooms rank 3× farther: 6/6 room torches lit, was 3/6), glTF 1/d² falloff windowed at the radius, I = 0.8·r², wall-mount lights 0.6 m off the flame (generator 0.6.1), walk height without sun, dim cool fill 0.15, ACES exposure 1.2. Shaft + torches: worst mesh 9 light sources ≤ material cap 10, 0 meshes dropping a light. ✅ change 1b, torches and shafts after mmo-main's review ([keep](img/v1-2-torch-keep.png), [cave](img/v1-2-torch-cave.png), [flames](img/v1-2-flames-close.png), [shaft pool](img/v1-2-shaft-pool.png), [shaft from below](img/v1-2-shaft-up.png)): torch ~2000 K (1, 0.46, 0.14), I = 0.6·r², no clipped wall pixel at a torch (near-white 1–4 px, was 419); flame sprites at the descriptor light point (alpha-blended over the kit's grey prongs) and a seeded ±10 % flicker shared by flame and light; shafts are one downward spot (48° cone, I = 6·r², outside the point pool), a dust cone and a pale sky patch above the hole. Cap with the spot: worst mesh 10 sources ≤ 11, 0 dropping. ✅ change 1c ([rubble](img/v1-3-rubble.png)): broken-ceiling debris is kk.dungeon.rocks_small (0.81 m high; rubble_half/large are 3.5 m wall collapses), a theme-neutral prop class, pushed into a cell corner (4 corners tried, centre last) so the pool lands on bare floor; generator 0.6.2; 3 600 kit dungeons 0 failing (the theme-neutral rubble exception goes once mmo-asset tags rocks_small for keep/quarters). ✅ change 2, contact shade ([keep](img/v1-4-contact-keep.png) + [zoom](img/v1-4-contact-keep-zoom.png), [cave](img/v1-4-contact-cave.png) + [zoom](img/v1-4-contact-cave-zoom.png); same camera, off | on): no SSAO pass: a chamfer distance transform of walk.bin's blocked samples (0.5 m, one R8 slice per level) sampled by a PBR material plugin at world XZ (floating-origin offset added back), shade = 0.7·exp(−d/0.45 m), faded out by 1.1 m above the level floor, on diffuse + ambient before fog and tone mapping; one texture fetch per fragment. ✅ change 3, ambient + corridor fog (order changed by mmo-main: dressing can't be judged in the dark) ([keep](img/v1-5-ambient-keep.png), [cave](img/v1-5-ambient-cave.png), [corridor keep](img/v1-5-fog-corridor-keep.png), [corridor cave](img/v1-5-fog-corridor-cave.png); same camera, before | after): walk-height fill 0.15 → 0.4, neutral (0.62, 0.62, 0.66) over a warm ground (0.16, 0.15, 0.14); EXP2 fog 0.02, dark warm (0.045, 0.04, 0.036), clear colour matched, walk height only. Floor between pools: mean 34 → 57, p10 24 → 49 (keep), 29 → 49 / 21 → 42 (cave); torch pools p98 199 / 174, still ~3–4× the floor. Contact shade re-tuned on the lifted base: 0.9·exp(−d/0.6 m), fade by 1.4 m ([keep](img/v1-4b-contact-keep.png), [cave](img/v1-4b-contact-cave.png), same camera, off | on). ✅ change 4, dressing + warm fill ([keep](img/v1-6-dress-keep.png), [mine](img/v1-6-dress-mine.png), [quarters](img/v1-6-dress-quarters.png), [cave](img/v1-6-dress-cave.png); same camera, before | after): recipe counts scale with room area (×1–3 from 9 cells; loot and pillars never), each piece picks its own variant, kit variants added to every class, a `clutter` class (boxes, bucket) along walls, 1–3 `tableware` pieces on every table (FreeFlags.OnTop: no floor footprint), torch coverage (a hashed torch never within 3 m of another; every wall edge within 8 m of one), the light pool biased to the facing direction (behind = 2× farther); fill sky (0.66, 0.62, 0.58); generator 0.6.3, 134 tests, 3 600 kit dungeons 0 failing. Open at pause: (1) in 30-cell halls the coverage rule gives the room more torches than the 8-light pool, so the far wall reads darker than before (a 12-light pool rendered black: shader light limit, not investigated); (2) parked input catalogue 70 (rev 56): flames emissive through `_FLAGS` (`applyFlagsShading`), `light.pos` = flame centre, scaffold torches lose `light` (place torch_lit), rocks_small tagged keep/quarters (then drop the DUNGN `NeutralProps` exception); (3) stair rooms are undressed by design (no torches) |

Order rationale: graph and layout are independent of tile metadata. Every check runs on placeholders before A3, so
M3 measures the kit, not the algorithm.

## 9. Open points

1. ~~Kit conventions~~ **Settled (§2.1):** half-edge model; joints on vertices own their arms' half-edges.
   Visual confirmation of every joint case in M3.
2. **Stairs as a level link:** 4 m rise over 4 m (45°) or 8 m (`stairs_long`, ~27°). MOTOR's slope limit decides which
   are walkable. Until then both are allowed and flagged.
3. ~~Locks without doors~~ **Settled (M3):** `wall_doorway` carries its leaf as a separate node (`wall_doorway_door`), so
   doors render open. A lock is a `wall_gated` gate, whose portcullis is baked in (cannot be raised). A secret is a
   plain-looking wall piece (`wall_cracked`) with the passage flag. The raised portcullis and a secret door go to
   ASSET (§10.4).
4. **Dungeon frame in the world:** realm-local frame with origin at vertex (0, 0, level 0). How an overworld entrance
   (TERRA POI) maps to it is SHARD/QUEST's concern, recorded here only as `entrance` marker + its yaw.
5. **Dressing recipes as data:** DUNGN-local JSON in the prototype, moved to CODEX when it exists.
6. **Walk contract assumptions (until MOTOR defines them):** step 0.25 m, sills 0.4 m, between stair cells 0.6 m;
   body radius 0.35 m (`WalkReachability.BodyRadiusM`). An unreached walk component is a pocket only if it contains a
   disc of the body radius: a 0.5 m sliver between rocks and a wall is ignored, an enclosed 1 m square still fails.
7. **One-way shortcuts (QUEST/MOTOR):** a one-way passage is a plain door in geometry (§5); gameplay enforces the
   direction. When it leaves a locked region (e.g. seed 3 medium, from behind lock 1 back to the entrance) the walk check
   floods it both ways and cannot prove the lock holds. QUEST/MOTOR own the direction; the check could honour it once
   the door carries a direction.

## 10. From prototype to module (refactor plan)

The prototype answered its question (report.md §7). This is the plan to turn it into the real L1 module. It is design
only, and nothing moves before KERNL and CODEX exist.

### 10.1 What survives as-is

- **The generator library `Mmorpg.Dungn`:**
  - the pipeline (graph → layout → raster → tiles → checks → walk → dress → markers → encode);
  - the half-edge wall model and the layout rounds;
  - arches and windows.
- **The independent checks:** coverage, AABB with the axis rule, dressing, walk reachability, graph. They stay in the
  pipeline and gate every bundle; a bundle with an issue is never served.
- **Bundle format v1:** `dungeon.json` (canonical JSON, identity hash), `tiles.bin`, `walk.bin` and their codecs. The
  C# writer and the TS reader stay together, with a golden round-trip test.
- **`CatalogueTileSource`** on ASSET's C# reader, and `dungn` CLI (`generate`, `batch`, `kit`).
- **The tests:** T1 suite, Slow kit tests, goldens (fixed bundle, round-0 layout streams) and `perf/parity.mjs`.
- **Not surviving:** the viewer is a lab (R8) and stays a lab. Its proven render recipe (structure merged per level at
  load, props thin-instanced, one shared material, side orientation from the template, the light budget of 8) is
  handed to RENDR as a spec, not as code.

### 10.2 What changes

| Area | Prototype | Module |
|---|---|---|
| Foundation | own `Core/Hash.cs`, `Rng` | KERNL's splittable RNG and hashing. The streams must stay byte-identical (goldens prove it), or the generator version is bumped with the switch |
| Content | `Recipes.cs`, `PropIds`, `Canonical`, graph presets, themes in code | CODEX files (recipes per role and theme, tiers, weights, presets). The CODEX version joins the bundle identity: `(seed, params, generator version, CODEX version, catalogue version)` |
| Markers | `tier`, `keyId`, role strings | carry CODEX ids (spawn table, loot table, encounter), so SPAWN, QUEST and ITEMS resolve them without DUNGN-side tables |
| Entry point | dev host `/api/generate` | `IDungeonFactory` (§10.3), called by QUEST. The dev host stays as a lab-only wrapper |
| Runtime state | none (the viewer animates nothing) | DUNGN stays L1 with **no `.Ecs` assembly**. Door, gate, key and secret state is runtime state owned by the module that owns interactables (QUEST or a shared L2 interactables piece), fed from the bundle's door list and markers |
| Hosting | viewer loads bundles | SHARD loads bundles through the bundle reader and creates one instance realm per dungeon (§10.3) |
| Navigation | walker on `walk.bin` in the viewer | PATHS consumes `walk.bin` (grid, heights, flags, stair links) and owns path queries; DUNGN guarantees reachability at generation |
| Client | viewer re-renders from bundles | R3: the client streams the bundle and never re-runs DUNGN. RENDR renders `tiles.bin` with the recipe above |
| Catalogue | latest or pinned per process | always pinned per request (the version is in the identity); the host caches tile sources per version |

### 10.3 Contract surfaces

| Surface | Consumer | Shape |
|---|---|---|
| `IDungeonFactory.Create(DungeonRequest)` | QUEST | request: seed, size preset, theme, objective shape (boss, key count, secret), level band, CODEX version, catalogue version. Returns a `DungeonHandle`: bundle id, location, summary (rooms, levels, entrance and exit poses, marker counts by type). Pure and deterministic, cached by identity. 5.5 ms p50 for the largest preset, so on demand in SHARD is fine; pre-baking stays possible |
| Bundle reader (`Mmorpg.Dungn.Bundle`, no Typhon) | SHARD, PATHS, tools | manifest (frame, rooms, doors, stairs, markers, lights, assets with anchor offsets), `tiles.bin` pieces, `walk.bin` levels and links |
| TS bundle codec (`client/packages/dungn`) | RENDR, CLINT, labs | same format; the only TS twin is the reader, never the generator (R3) |
| `walk.bin` | PATHS (and MOTOR for floor height) | 0.5 m cells, flags (walkable, door, stair, hazard, secret), heights in mm, stair links (upper landing ↔ ramp top). Windows are non-passable by construction |
| Markers | SPAWN, QUEST, ITEMS | entrance, exit, key, lock, secret, loot, spawn, boss, encounter, each with pose, room, level and CODEX id |
| Realm handoff | SHARD | realm-local frame (origin = vertex (0, 0) of level 0, y = −4·level); the overworld POI ↔ `entrance` pose mapping belongs to SHARD and QUEST |
| Tile query (`ITileSource`) and A3 metadata | ASSET | DUNGN owns the query interface; ASSET owns the descriptor fields (covers, opening, anchor offset, mount, light, theme tags) |

### 10.4 Kit gaps for ASSET (from report.md §5)

| Gap | Priority | What ASSET would add |
|---|---|---|
| Raised portcullis | High | split `wall_gated`'s portcullis into its own node (as `wall_doorway` does with its leaf), so unlocked gates can open |
| Door leaf hinge metadata | High | the leaf exists, but the hinge is guessed (the leaf's −x edge). Add a hinge point and axis to the descriptor so renderers stop guessing |
| Secret door | Medium | a wall variant with a pivot panel, same covers as `wall` |
| Cave wall set | Medium | rock walls and joints on the same half-edge grid (enables a cave theme) |
| Crypt props | Medium | coffin, sarcophagus, altar, bones, tagged `theme:crypt` |
| Mine-theme tags | Low | tag fitting existing props `theme:mine` (banners, beds, bookcases, tables are missing there) |
| Ceiling variants | Low | beams, broken ceiling |
| Pit / chasm edge | Low | floor-edge pieces for hazard cells |
| Diagonal walls | Low | 45° wall and 135° joint (octagon and round rooms) |
| Composite stairs | Low (DUNGN side) | assemble `stairs_modular` left / centre / right for wider stairs |

### 10.5 Order of work

1. KERNL lands: switch RNG and hashing, goldens unchanged (or version bump).
2. CODEX lands: move recipes, presets and themes; add the CODEX version to the identity; markers carry CODEX ids.
3. Extract `Mmorpg.Dungn.Bundle` (reader) and `client/packages/dungn` (TS codec); define `IDungeonFactory` with QUEST.
4. PATHS and SHARD integrate against the bundle reader (T2/T3 tests on their side); interactables own door and gate
   state.
5. RENDR adopts the render recipe; the viewer keeps running as the lab.
