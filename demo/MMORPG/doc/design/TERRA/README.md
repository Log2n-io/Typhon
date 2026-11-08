# TERRA — world generator (prototype)

**Owner:** `mmo-terra` — [session](https://claude.ai/code/session_01UCUesuC6QN1teD8sESJsNM), coordinated by `mmo-main`
**Date:** 2026-11-06
**Status:** Approved by `mmo-main` (2026-11-06) with review changes 1–6 folded in; M0 next
**Depends on:** ASSET (catalogue, through TERRA's own asset-query interface). **Consumed by (later):** RENDR, MOTOR,
PATHS, SHARD, BUILD, QUEST, SPAWN through the bundle format.

> Prototype brief: [`prototypes.md` §2](../0MAIN/prototypes.md). It answers one question with evidence: **with KayKit assets,
> a faceted low-poly heightfield and Babylon.js, what world size, density and look hold a stable 60 fps, and does
> procedural layering give believable geography?** The generator is C# from day one and survives into the real
> module; the editor and renderer are throwaway (RENDR takes over).

---

## 1. Constraints taken as given

| Source | Constraint |
|---|---|
| D1 | Faceted low-poly heightfield, flat-shaded triangles; KayKit props on top |
| D3 | Formats sized for a 64 km edge; first continent 16 × 16 km; size is a parameter |
| D4/D5 | Positions computed in double, rounded once to float32; chunk-local float32 + double chunk origin |
| D6 | Babylon `useLargeWorldRendering`; instance matrices relative to their chunk |
| D7 | Client and server collide against the same baked chunk bytes; collision surface = rendered triangles; border posts from global grid indices ⇒ bit-identical edges (tested); holes are a mask |
| D12 | Right-handed scene, glTF data verbatim |
| R3, R5 | No C#/TS twin of the generator (the client renders baked data); no mutable statics |
| §7.1 | Each chunk lists the assets it needs (streaming granularity) |

## 2. World frame and grid

- **Frame:** metres, +Y up, right-handed. **East = +X, North = −Z** (a map seen from above with X to the right puts +Z
  towards the viewer). Tested with asymmetric data: a seed whose only mountain is placed north-east must show it
  top-right on the 2D map and at `x > 0, z < 0` in 3D.
- **Origin at the continent centre.** Coordinates stay within ±size/2: ±32 km on a 64 km world, so the float32 step is
  at most 3.9 mm, half of what a corner origin gives.
- **Post grid:** spacing `s` (parameter, default **4 m**, power of two). The world has `N = size / s` cells per side and
  `N + 1` posts. A post's world position is `−size/2 + g · s` in double, which is exact because `s` and `size/2` are
  exact binary values.
- **Chunks:** `C` cells per side (parameter, default **64** ⇒ 256 m chunks at 4 m). A 16 km world is 64 × 64 = 4 096
  chunks; a 64 km world is 65 536 chunks. A chunk owns its `C × C` cells and stores `(C + 1)²` posts. Border posts are
  duplicated in both neighbours, computed from the same global index, so their heights are bit-identical.
- **Triangles:** each cell is split along one diagonal, chosen to follow the terrain: the diagonal joining the pair of
  opposite posts with the smaller height difference, which keeps ridges and valleys sharp. The choice is **stored** as
  one bit per cell, so collision code reads the bit instead of re-deriving the rule.
- **Typhon partition alignment: decoupled, nested sizes** (swgclient-p2, 2026-11-06):
  - Chunks and Typhon spatial/replication cells are independent in code and in the bundle contract. The cell size is a
    server tuning knob: it drives clusters, query cost, the replication window and the view-radius ceiling. Tying the
    chunk to it would make every retune rebake the continent, and would make chunks a gameplay boundary (D5) by the back
    door.
  - Sizes **nest**: a Typhon cell = chunk × 2ᵏ (256, 512, 1024 m…), sharing the centre origin. A cell then covers whole
    chunks, so a per-cell server job never straddles one. Cost is zero: sizes are powers of two and `size/2` is exact.
  - Pitfalls for SHARD:
    - the Typhon grid's world bounds must be exactly `±size/2`, or nesting silently breaks;
    - props become entities at their own position and size, never chunk-sized;
    - a chunk is never a spatial entity: a 256 m AABB in the players' grid bloats cluster extent and query cost. If
      chunks ever need an ECS presence, give them their own non-spatial archetype.
  - For reference, SWG used a 256 m spatial cell (= replication cell) on 16 km. A finer replication cell measured
    2.4× more expensive. The view radius is capped at ~5 cells (`ReplicationGrid.MaxWindow` 16). 64 km = 65 536 cells
    at 256 m: grid memory and the replication window at that scale are unmeasured (SHARD's concern, not TERRA's).

## 3. Generation pipeline

Two tiers. This tier split is the main design choice.

1. **Global plan (coarse):** whole-world passes on a coarse raster with cell `R` (default **32 m**: 512² for 16 km,
   2 048² for 64 km). These are the passes that need global context: shape, climate, hydrology, POIs, roads. Output: a
   `WorldPlan` of rasters, vectors (rivers, roads, POIs, lake outlines) and spatial indexes.
2. **Chunk bake (fine):** every fine post, cell and instance is a **pure function of `(WorldPlan, global index)`**. No
   neighbour filters run at fine resolution. Consequences:
   - Chunks bake independently and in parallel. A chunk baked alone equals the same chunk from a full bake.
   - Seams are identical by construction, and the test proves it.
   - There is no halo to get wrong. SWG's `HaloRows` existed because its slope filters read neighbour rows.
   - The dev host can bake **lazily**: regenerate = global plan + only the chunks the camera asks for.

**Determinism:**
- `(seed, params, generator version, catalogue version)` → identical bytes. Tested by comparing a bundle's sha256
  serial vs parallel, and across two runs.
- Every random draw comes from a counter-based hash of `(seed, stream id, coordinates)`, never from a sequential RNG
  shared across chunks.
- The height path uses only `+ − × / sqrt` and integer hashing. Noise is gradient noise from a hash; there is no
  `Math.Sin`/`Pow`/`Exp`, so a bundle regenerates identically on x64 and arm64.
- KERNL does not exist yet: the hash and the splittable RNG live in `Mmorpg.Terra/Core` and move to KERNL when it
  exists.

### 3.1 Layers

Each layer is one stage: inputs → outputs, timed, with its own parameter record. It can be **disabled** (its output
becomes a neutral default, e.g. no rivers) and **shown** (an overlay in the editor).

| # | Layer | Tier | Algorithm | Output |
|---|---|---|---|---|
| 1 | **Continent + elevation** | coarse + fine | Land mask = domain-warped fBm minus a radial falloff (fraction of land, coast roughness and number of land masses as parameters). Mountain ranges = a few seeded ridge polylines across the land, with ridged multifractal noise weighted by distance to the ridge. Base height = mask × (plains fBm + ranges). Fine tier: bicubic upsample of the coarse height + fine detail noise. Its amplitude and wavelength are what *make* the facets read as rock or hill; they are faceting parameters, measured in screenshots | `height` (coarse), fine heights |
| 2 | **Climate** | coarse | Temperature = latitude gradient (north colder) − lapse rate (6.5 °C/km) + low-frequency noise. Moisture = a wind march: each row is swept along the prevailing wind, the air picks up moisture over water and drops it in proportion to uplift ⇒ rain shadows behind ranges | `temperature`, `moisture` |
| 3 | **Biomes** | coarse | Whittaker lookup `(temperature, moisture) → biome` from a table: ocean, beach, grassland, temperate forest, boreal forest, swamp, savanna, desert, tundra, alpine rock, snow. Beach and alpine are overridden by height/slope. The table is data (CODEX later). The fine tier blends at borders with hashed dither, not a hard raster edge | `biome` |
| 4 | **Water** | coarse | Sea = below sea level and connected to the world edge (flood fill). Depressions: priority-flood (Barnes 2014). A pit deeper than `lakeMinDepth` stays a **lake** with a flat level at its spill height, the rest is filled. D8 flow direction + flow accumulation. **Rivers** = cells whose accumulation passes a threshold, traced to the sea or a lake, simplified to polylines with width ∝ √flow. Fine tier: channel carved by distance to the polyline, beds monotonic downstream | `water level` per lake, river polylines, sea mask |
| 5 | **POIs** | coarse | Per type a suitability score: **town** = flat (≤ `TownMaxSlope`), near a river or the coast, temperate, AND inside the largest region connected by road-legal grades (a town on a cliff-ringed plateau could never be joined by road); **lair** = forest/mountain/swamp/tundra, ≥ `LairFromTownM` from towns; **ruin** = moderate ground; **fortress** = prominent ground within `FortressFromRoadM` of a road (placed after the roads). Greedy in descending score (hashed jitter for variety, ties on the cell index), minimum spacing per type and across types; counts per 16 km scaled with the area. Pad = mean coarse height over the radius; the fine tier flattens it with a blend ring | POI list (type, position, radius, pad height) |
| 6 | **Roads** | A* grid (`GridM`, default 16 m) | Links = Gabriel graph over towns, pruned to MST + the shortest fraction of the rest (loops), routed in a **total order** (MST by length, then extras, ties by hash of the ids) because reused road cells get cheaper. A* 8-neighbour: cost = length × (1 + penalty·(grade/max)²) × reuse factor on existing road, impassable above `MaxGrade` and on sea/lake, a bridge cost on river cells. Window = max(param, ¾ of the link length), with a whole-world retry. Path → smoothed bed profile (pinned to pads at the ends) → Chaikin → a final **grade limiter** so no segment exceeds `MaxGrade`. Fortress spurs join the nearest road. Fine tier: bed cut/filled across the width, shoulders blended; pads win; bridges keep the river channel. ~~Rendered as one ribbon mesh~~ **D25 (Loïc, 2026-11-07): roads are terrain texturing, never extra geometry.** Beds stay graded terrain heights; the surface becomes a per-cell layer in the patch tiles (D24) drawn by the terrain shader, the same layer that later carries DYNTR's wear (one road/wear layer, not two); bridges keep their decks (catalogue props). The `RoadRibbons` mesh is retired with §7.1 item 6 | road polylines (double) + bed profile + bridge flags |
| 7 | **Zones** | fine | Inside each biome, from rules in order: **farmland** = flat, within `farmRadius` of a town, not forest; **rock field** = slope > threshold or alpine; **forest** = a forest-density field (noise × biome forest affinity) above a threshold; **meadow** = the rest. The zone is per cell, also used for ground colour | `zone` per cell |
| 8 | **Scatter + dressing** | fine | Scatter (§3.2) per zone/biome class: tree, bush, rock, grass, flower. Dressing: a town = a plaza at the POI centre, streets continuing the roads that enter, lots along the streets, buildings from the Medieval Hexagon pack as **exterior dressing** (D20: non-enterable, `class:building`, `building:<role>`, with LODs), placed through a **lot model = footprint + door side + pad** so a building can later be replaced by an enterable one assembled from a character-scale modular kit; walls/fences (`class:town_wall`, `class:fence`) and street clutter (`class:clutter`, `kit:street`) from Hex/Dungeon/Resource. **Only RPG/medieval assets (D19): City Builder and Furniture are excluded.** A lair, ruin or camp = a small recipe over `kit:lair|ruin|camp` around the pad. Dense grass uses `grass_density:field` tufts (14–44 tris), clumps (400+ tris) only sparsely | instances per chunk |

### 3.2 Scatter that ignores chunk borders

Poisson-like spacing without a global pass, as a jittered hash grid in **global** coordinates:

1. One scatter grid per class, with cell size = the class's minimum spacing `d`.
2. Each grid cell gets one candidate position from `hash(seed, class, cell)`.
3. Classes are processed in a **fixed priority order** (tree > rock > bush > flower > grass). The candidate is kept if:
   - a density test passes: hash < density(zone, biome) × the global density multiplier;
   - masks allow it: not water, not road, not a POI pad, slope ≤ the class's limit;
   - it wins against the conflicting candidates of its own class in its 8 neighbours (lower hash wins);
   - and it lies farther than the larger of the two footprint radii from every **kept** candidate of a higher-priority
     class.
   Every winner, including the higher-priority ones it tests against, is recomputed from global cells, so the result is
   the same whichever chunk evaluates it.
4. The instance goes to the chunk that contains it. Yaw, scale and asset variant come from the same hash.
5. **Ground contact:** instance y = the collision surface at (x, z): the triangle chosen by the cell's diagonal bit,
   interpolated from the stored f32 heights. It never comes from the coarse or bicubic height, or props float or sink
   on facets.

**Density sweep without regeneration:** each instance carries an 8-bit `keep rank` (hash quantile). The client draws
instances with `rank < multiplier × 255`, so density can be swept at runtime from 0 to the baked maximum.
As built: density is capped at 1 so the rank is uniform; the sweep equals a scaled bake except that cross-class
suppression stays decided at full density (thinning trees does not bring back the bushes they suppressed).

### 3.3 Asset-query interface (owned by TERRA)

```csharp
public interface IPropSource
{
    // "props for class tree, biome temperate, spacing ≥ N, slope ≤ S"
    IReadOnlyList<PropChoice> Query(in PropQuery q);
}
public readonly record struct PropQuery(string Class, string Biome, string Use, double MinSpacingM, double MaxSlope);
public readonly record struct PropChoice(string AssetId, double Weight, double FootprintRadiusM, double HeightM, double PackScale);
```

- **`PlaceholderPropSource`:** boxes sized per class. This is what M0–M3 run on.
- **`CatalogueDrivenPropSource` (M4):**
  - reads the published catalogue (bounds, triangles), mapping class/biome to tag queries in a table owned by TERRA
    until ASSET publishes `class`/`biome`/`use`;
  - footprint = the catalogue's `footprint_m` (ASSET rev 2); it is the spacing floor until collider radii exist, then
    the floor becomes the collider radius (canopies may overlap);
  - forests are composed by a `shape:` mix (pine, conifer_stacked, broadleaf_round, broadleaf_box, umbrella, bare; requested
    from ASSET, `class:tree_bare` as fallback), dead trees a separate low-weight pick;
  - biome membership comes from the asset's shape (ASSET tags); **colour variant is TERRA's choice**: climate fields +
    a regional palette noise → a set of `variant:colorN`, kept in step with TERRA's ground colours;
  - `PackScale` = a per-pack parameter, default 1 for every pack (D15: KayKit 1:1; ASSET publishes City ×5.3 and Hex
    ×8.9 pre-scaled into the GLB since catalogue 5). `source.scale` is read as information only;
  - catalogue access goes through **ASSET's C# reader** (decided: one reader, owned by the contract owner, due before
    M4). No stopgap parser in TERRA.

## 4. Bundle format

The contract TERRA owns (producer-owned, [module map §5](../0MAIN/README.md#5-dependency-graph)). It is versioned like ASSET (`schema` = breaking change;
unknown fields ignored). Binary is little-endian. A C# writer and reader live in the library; a TS reader lives in the
web app (a reader is not a twin: it decodes bytes, it does not regenerate them).

```
<bundle>/
  world.json              manifest
  map/<layer>.bin         coarse rasters for the 2D map and overlays (u8/u16/f32, header + raw)
  chunks/<cx>_<cz>.bin    one file per chunk, cx, cz ∈ [0, N/C)
```

### 4.1 `world.json`

- **Identity:** `schema`, `generator_version`, `seed`, the full `params`, `params_hash`, `catalogue_version`.
- **Geometry:** `size_m`, `spacing_m`, `cells_per_chunk`, `origin` (world position of post 0), `sea_level_m`.
- **Tables:**
  - `biomes[]`: id, name, colour;
  - `zones[]`;
  - `assets[]`: the global asset table, index → asset id, `pack_scale`;
  - `pois[]`: type, position (double), radius;
  - `roads[]` and `rivers[]`: double polylines and widths;
  - `lakes[]`: id, level, outline.
- **Chunk index:** byte size per chunk, plus min/max height for culling before load.
- **Stats:** per-stage generation time.

### 4.2 `chunks/<cx>_<cz>.bin`

| Section | Content | Size at C = 64 |
|---|---|---|
| Header | magic `TRCH`, schema u16, flags u16 (bit 0 = water present), cx, cz i32, `origin` 3 × f64, spacing f64, C u16, asset count u16, instance count u32, total bytes u32, reserved. Sections follow in the order of this table; their sizes derive from C, flags and counts, so no offset table | 64 B |
| Heights | f32 `(C+1)²`, row-major z-outer. Chunk-local x, z are implicit (`i · s`, exact); **y is world height** (origin.y = 0, see note) | 16.9 KB |
| Diagonal | 1 bit per cell | 512 B |
| Holes | 1 bit per cell (all zero in the prototype; the field exists for D7) | 512 B |
| Surface | u8 per cell: zone/biome surface id (scatter, collision material later; no longer the render colour) | 4 KB |
| Ground colour | **schema 2.** RGB565 u16 per post `(C+1)²`: a radial-weighted mean (radius 2.2 cells) of the surface colours of the cells around the post, × a ±6 % brightness noise (~36 m). A facet takes the mean of its three posts, so the ground is a continuous field with flat facets, no cell-aligned blocks. Border posts read global cells, so neighbours store the same value (seam invariant) | 8.3 KB |
| Water | f32 water surface height **per post** `(C+1)²`, world y, same grid and rule as heights (a river slopes smoothly downstream instead of stepping cell by cell); plus a **wet bit per cell**. Dry posts store their ground, except posts beside a lake, which store the lake level so the renderer draws one flat surface under the shore (the terrain's depth test cuts the shoreline along the facets); the wet bit alone says where water is. A section flag says "no water in this chunk" so a dry chunk stores nothing | 0 or 17.4 KB |
| Asset list | u16 indices into `assets[]` used by this chunk (§7.1 streaming) | small |
| Instances | per instance: asset u16, keep rank u8, flags u8, chunk-local position 3 × f32, yaw u16, scale u16 (fixed point) | 20 B each |

- **Note on y:** D5 asks for chunk-local data. X and z are local. Y keeps origin.y = 0 on purpose: a per-chunk Y origin
  would make border posts' *stored* values differ between neighbours even though their world heights agree, which
  breaks the byte-level seam test. |y| < 8 km ⇒ the float32 step is ≤ 0.5 mm.
- **Collision data for MOTOR (D7):** heights + diagonal bit + hole bit, plus water posts + wet bit for swim depth. That
  is the entire surface, and MOTOR reads it from these bytes on both server and client. `mmo-main` records these terms
  with D7.
- **No per-chunk datum, ever.** A per-chunk quantisation origin puts neighbours on different grids, so the same surface
  decodes up to one step apart: cracks at seams, and MOTOR disagreeing across a border. If bytes force quantisation
  later, it is against a **global** datum (sea level).
- **Headings:** none in the bundle except asset yaw in the glTF frame, until the heading convention is fixed with MOTOR.
- **Estimate (to be measured):** ~30 KB of terrain per chunk + instances. 16 km ≈ 4 096 × (30 KB + instances) ≈
  150–300 MB raw. If streaming bytes matter, heights could become u16 quantised against a global datum and decoded identically everywhere;
  that is a measured decision, recorded in the report.

## 5. Architecture

```
Mmorpg.Terra (lib)  ── WorldPlan  ←  stages 1–7 (coarse)
                    └─ ChunkBaker ←  fine pass + scatter    →  BundleWriter / BundleReader
Mmorpg.Terra.Cli    terra generate | bake-all | verify | stats      (headless, the 64 km run)
Mmorpg.Terra.Host   ASP.NET Core :5310 — lazy bake + cache
web (Vite :5311)    editor: renders, edits params, measures — never generates
```

### 5.1 Dev host API

| Endpoint | Does |
|---|---|
| `GET /params/schema` | Parameter records with ranges, defaults and the layer each belongs to, so the editor's panels are generated, not hand-written |
| `POST /generate {seed, params}` | Builds the `WorldPlan`, returns `{bundleId, world.json}`. `bundleId = hash(seed, params, versions)`; plans are cached (LRU) |
| `GET /bundles/{id}/map/{layer}.bin` | Coarse raster |
| `GET /bundles/{id}/chunks/{cx}_{cz}.bin` | Bakes on first request, then served from cache. Response header carries the bake time |
| `POST /bundles/{id}/bake-all` | Full bake to `TERRA/generated/<id>/`, with timing |
| `POST /perf` | The editor posts measurement runs (JSON); saved under `generated/perf/` for the report |

### 5.2 Editor (web)

- **Stack:** Vite 8.3.0, TypeScript 6.0.3, Babylon 9.26.2 (SWG's versions), WebGL2, `useLargeWorldRendering`,
  `useRightHandedSystem` set before anything loads.
- **URL = state:** `?seed=…&p=<base64url params>&cam=x,y,z,pitch,yaw&vd=<m>`. `p` holds only the parameters that
  differ from the defaults; diagnostic keys (`lwr`, `perfGpu`) are kept. A view can be shared and reproduced.
- **Panels:** one per layer (enable, show, parameters from the schema), plus regenerate, a density multiplier, view
  distance and per-class draw distance.
- **2D map:** canvas of the coarse rasters with overlays (elevation, temperature, moisture, biome, flow, zones, sea,
  rivers, roads, POIs). Clicking teleports the 3D camera.
- **3D cameras:** fly (free, speed by altitude) and walk (eye height a parameter, see §8.3). The walk camera clamps to
  the triangle under it, using the same heights + diagonal as collision. It is the editor's own sampler, not MOTOR.
- **Streaming:**
  - rings around the camera with fetch + decode in a Web Worker;
  - priority by distance, a cap on concurrent requests, unload with hysteresis;
  - each loaded chunk keeps ONE source tile (`render/patch-tile.ts`): LOD 0 (~22 KB) while it is drawn within LOD 2,
    and a LOD-3 tile (~1 KB) beyond;
  - a LOD change uploads a tile derived on the CPU from that source into the target LOD's atlas;
  - only a change to a LOD finer than the source refetches the chunk, and the old tile stays drawn until then;
  - the walk sampler uses the LOD-0 source (heights + diagonal), always present under the camera;
  - chunk load latency is measured request → first frame drawn.
- **Terrain (D24):**
  - M4 study 1 ([report](report.md#m4-study-1-terrain-batching-d21-2026-11-06)) chose ONE thin-instanced patch mesh per
    LOD, with its shader reading the chunk from per-LOD texture atlases. That gives 3–4 terrain draws at any view
    distance, against 149 for one mesh per chunk at 3 km.
  - A LOD-k tile holds only what LOD k draws:
    - posts at stride 2ᵏ, plus one skirt depth per edge segment;
    - cell flags (surface, wet, diagonal) plus the south and east skirt colours;
    - water posts plus per-block water levels.
  - Atlas capacities are 64 / 192 / 512 / 1024 / 4096 tiles for LOD 0–4: an 8 km view (~2 900 chunks) fits in 9.9 MiB.
    A full atlas draws the chunk one LOD coarser rather than not at all.
  - The shader rebuilds the faceted look of the M0–M3 meshes exactly: face normal, surface colour, per-triangle shade,
    rock tint by facet slope, biome-border dither. It runs as a StandardMaterial plugin, so lighting and fog are
    unchanged.
  - The M0–M3 per-chunk mesh builders (`web/src/dev/reference-mesh.ts`) are kept only as the parity oracle, used by the
    tests and by the on-demand dev check.
  - **LOD:** stride 2ᵏ beyond rings (with hysteresis), with skirts against cracks. Collision is always LOD0, so a distant
    LOD changes nothing but pixels.
  - **Diagonals in the patch (D7):** the patch is non-indexed and fixes no diagonal; each vertex only encodes (cell,
    triangle, corner), and the shader places it.
    - LOD 0 reads the cell's stored diagonal bit, so the rendered triangles ARE the collision triangles. Proofs:
      - the real GLSL run through transform feedback on chunks with 5 %, 53 % and 63 % flipped cells gives 0 differing
        triangles against the per-chunk mesh at every LOD;
      - a unit test samples the rendered surface against the collision sampler at 10 000 points, within ≤ 1 mm.
    - LOD ≥ 1 re-chooses each coarse cell's diagonal from its corners (`chooseFlip`), as the per-chunk mesh does. It
      only changes pixels: collision is always LOD 0.
- **Props (D21):**
  - one thin-instance mesh per (asset, LOD level) for the WHOLE visible set, not per chunk group: draws stay flat as
    content grows (ASSET's forest reference: 50 k trees in 72–96 draws);
  - per-instance matrices relative to a floating group origin (D6), rebased in batches when the camera moves far;
  - as built: the visible set is range-limited on the CPU and the meshes are drawn with `alwaysSelectAsActiveMesh` (no
    per-mesh box). Before directional shadows arrive they need the bounds of their visible set (AVATR pitfall);
  - never share geometry between two instance sets: Babylon 9.26 stores thin-instance matrices ON the geometry, and
    mesh.clone() shares it, so every clone would draw the last clone's instances (DUNGN pitfall). One mesh per (asset, LOD)
    built from the loaded geometry, or makeGeometryUnique() before setting a buffer;
  - an environment texture is set before metallic KayKit PBR props load (Hex/Dungeon metal renders black without one):
    the editor bakes its own sky + ground into a reflection-probe cube once, as AVATR does (no external HDR);
  - investigated next: one mesh per pack (KayKit packs share one atlas) with per-instance variant selection;
  - world dressing (camps, lairs, guard posts) uses only `style:fantasy` props by default (D19, ASSET catalogue 23);
  - per-class draw distance (grass ≪ bushes < trees); every series reports draws AND GPU state changes per frame;
  - **LOD / impostor switch:** screen-space error threshold t, per hardware class (D23). `error_m` is a worst case, so
    1 px is far too conservative (AVATR: LOD1 would only start below ~19 px). AVATR settled on t = 6 px with 15 %
    hysteresis on desktop.
    - M4 compares t = 1/3/6/10 px for trees, rocks, bushes and impostors, judged visually and on draws, triangles and
      vertices.
    - Goal: props and characters share one t per class if the visuals agree.
- **Water:**
  - a sea plane following the camera;
  - lakes and rivers (D24): one thin-instanced water patch per LOD (to LOD 3, ~3 km), over the chunks that have a water
    section, reading the water part of the chunk's LOD tile:
    - per block (stride 2ᵏ), drawn if any fine cell is wet or any post stores a level other than its ground;
    - the level is the highest such value, and dry corners take it, so the flat surface runs under the shore and the
      terrain's depth test cuts the shoreline along the facets;
    - a dry block collapses to a point;
    - parity with the M3 water meshes is proven by transform feedback (report).
- **Perf panel:**
  - fps, frame ms (p50/p95/p99 over a window);
  - draw calls, active meshes, triangles drawn;
  - instances drawn per class, chunks loaded per LOD, GPU memory (own buffer accounting), JS heap;
  - chunk load latency p50/p95.
- **Benchmark mode:**
  - scripted camera paths (ground walk along a road, 300 m flyover, a vista spin), each a fixed duration, results
    posted to the host;
  - a density sweep runs the same path at multipliers 0.25…4 to find the highest one holding 60 fps.

## 6. Project layout

```
demo/MMORPG/TERRA/
  .gitignore                    bin/ obj/ node_modules/ dist/ generated/
  Terra.slnx                    the prototype's own solution until mmo-main adds it to Mmorpg.slnx
  src/
    Mmorpg.Terra/               Core/ (hash, RNG, noise, grid), Plan/ (stages 1–7), Bake/ (chunk, scatter, towns),
                                Bundle/ (format, writer, reader), Props/ (IPropSource + sources), Params/
    Mmorpg.Terra.Cli/
    Mmorpg.Terra.Host/
    Mmorpg.Terra.Tests/         NUnit. T1 (< 2 s, R7) on 2 km worlds; the 16 km seam and determinism runs are
                                T2 ([Category("Slow")] fixture); the 64 km bake is a manual CLI run
  web/
    package.json                "@mmorpg/asset": "file:../../ASSET/reader-ts"
    src/  main.ts  bundle/ (TS reader, worker)  render/ (terrain, props, water, sky)
          editor/ (panels, map2d, url)  cameras/  perf/  bench/
```

Evidence: `doc/design/TERRA/report.md` + `img/`.

## 7. Milestones

Each milestone ends with a report to `mmo-main`. Times are on Loïc's 7950X; fps on his GPU. Status: ✅ done, 🔄 in progress,
⏸️ blocked (reason given); kept current in the same change as the work. Evidence: [report.md](report.md).

| # | Deliverable | Acceptance criteria (measurable) |
|---|---|---|
| ✅ **M0** Skeleton — flat 16 km streams, URL state round-trips | Projects, host, editor shell, perf panel, flat chunks streamed, URL state | `dotnet build` + `npm run build` clean; the editor shows 16 km of flat chunks streaming around a fly camera; the perf panel shows all its fields; reloading a shared URL restores seed, params and camera |
| ✅ **M1** Elevation + format — 0 seam mismatches, deterministic, schema 1 frozen | Layer 1, chunk format v1, faceted terrain, LOD + skirts, walk camera, elevation overlay | **Seam test:** 16 km bake, every shared edge post (heights, and water posts from M2) compared byte for byte ⇒ **0 mismatches**. **Determinism:** two runs and serial vs parallel ⇒ identical sha256 per file. **Isolation:** chunk baked alone == chunk from a full bake. Seam and determinism runs are T2 (§6). **Frame:** the asymmetric-seed test passes. 16 km full bake time recorded |
| ✅ **M2** Climate, biomes, water — 10 seeds pass the water checks | Layers 2–4 + overlays, water rendering | Automatic checks over 10 seeds: 100 % of rivers end in sea or a lake; river beds never rise downstream; lake levels flat and ≤ their rim; water posts pass the seam test; biome map has no single-cell islands after dithering. Screenshots: coast, mountains |
| ✅ **M3** POIs + roads — 10 seeds pass; gate series in window #2 (near-idle, re-run due) | Layers 5–6 + overlays, pads, road beds | Over 10 seeds: all spacing constraints hold; the town road graph is connected; no road segment exceeds `maxGrade`; no road under water except bridges; road beds continuous across chunk borders (seam test extended to road cells). Screenshots: road, town site, lair site |
| ✅ **M4** Zones + scatter + dressing — steps below (closed 2026-11-07) | Layer 7–8, placeholder boxes, then KayKit through `CatalogueDrivenPropSource`; per-chunk asset lists; town dressing | **Draws and GPU state changes measured first** as a series vs instance count (D21: one thin-instance mesh per (asset, LOD) over the whole visible set; draws must stay flat). Scatter isolation: instances of a chunk baked alone == full bake; 0 instances on water, roads or pads (check); **0 overlapping footprints** across classes (check); **ground contact** \|instance y − surface(x, z)\| ≤ 1 mm (check); per-chunk asset list == the set of assets its instances use; the density multiplier changes the drawn count with no regeneration. Screenshots: town, forest, vista |
| ✅ **M5** Measure + verdict — 16 km recommended, full density, vd 1.5 km (6 km desktop); [report](report.md) (2026-11-07) | Benchmark runs, 64 km headless bake, report | All of [prototypes.md §2](../0MAIN/prototypes.md) acceptance: 16 km time, 64 km time and bytes, seam test, fps / draw calls / triangles / instances / view distance / chunk latency / memory at ground and at 300 m, max density at 60 fps, the 7 screenshots, verdict on size, density and view distance |

**Open after M4** (none blocks M5; each is recorded where it lives):
- ⏸️ Road / footprint field streaming (per-chunk tiles or clipmap, 2 m for wear) before DYNTR ask C or a 64 km world (D25 condition).
- ⏸️ GPU timer reading and the skyfog / grass / A2C GPU A/Bs (parked by Loïc; the M5 checkpoint re-measures).
- ⏸️ Town window glow at night (no asset yet; ASSET would need emissive window flags like the lanterns).
- ✅ (2026-11-07, after M4) river mouths: river water fades out within 0.8 m of sea level and turns to the sea's lit tone within
  3 m (no dark river block stacked on the sea; what stays darker is the carved channel bed seen through the sea plane);
  market stalls: `stall` was missing from `DressingRoles.Props`, so the role never resolved: now a ring of 3–8 stalls at 70 %
  of each plaza radius, fronts facing the centre (seed 1: 46 stalls over 8 towns, test `MarketStallTests`; generator 0.7.4,
  golden updated); shore props checked: catalogue-41 pebbles, flax and beach rocks present on beaches (106 / 158 / 85 in the
  chunks around the seed-1 mouth at (−4032, 2624)), sea coasts only by design (lakes have water plants).
- Limits recorded, not bugs: impostor atlas blocks are first-fit and never freed (GPU memory grows with what a session sees);
  a far impostor waits for its base mesh to load (an impostor-only path from descriptors would show far forests sooner).

**M4 steps** (the order relayed by `mmo-main`, 2026-11-06):

| Step | Status |
|---|---|
| Study 1: terrain batching (D21) | ✅ option C chosen (D24): 3–4 terrain draws at any distance, 0 differing triangles vs mode A |
| D24: terrain + water as patches, mode A and the LOD re-request removed | ✅ 11–13 draws for the whole scene, 500 m → 3 km |
| Per-LOD atlases (8 km view) | ✅ 2 895 chunks, 12 draws, 9.9 MiB GPU, parity intact |
| Water z-fighting fix | ✅ hits 777 / 51 / 34 → floor + 9 / 6 / 14 px; river-mouth stacking on coastline blocks goes to the water study |
| Zones (layer 7) + scatter (layer 8a) through `CatalogueDrivenPropSource` | ✅ all scatter checks pass (0 on water/roads/pads, 0 overlaps, contact 0.008 mm); 69 KB, 22 ms per chunk |
| Prop rendering: placeholders per class | ✅ 86 k instances in 4 draws |
| Prop rendering: KayKit per (base model, LOD), variants collapsed (UV offset), impostors, draw series, 1/3/6/10 px | ✅ 151–180 draws, 0.55 M tris at t = 6 px; variant parity max diff 0 |
| Natural look: clustering, soft forest edges, edge shrubs | ✅ first pass (screenshots in report) |
| Code review (high) after real props | ✅ 18 findings fixed (3 high), tests added and mutation-checked |
| Look pass 1: grove colours + accents, harder clustering, thickets, savanna woodland ground | ✅ (screenshots m4-look-*) |
| New nature classes (log, water plant, flower, mushroom; ASSET catalogue 35) | ✅ all 8 classes checked; water plants on the surface |
| Ground colour: continuous per-post field (schema 2), border dither retired | ✅ 0 ground seam mismatches, parity intact (m4-ground-colour-*) |
| Ancient trees + saplings (catalogue 39), class byte bits 0–3 | ✅ 68 ancient / 769 saplings over 27 chunks |
| Dressing: towns (lots, Hex buildings), fortresses, lair / ruin / camp kits | ✅ first pass (m4-dress-*); streets and walls open |
| Code review (high) after dressing | ✅ 3 high, 5 medium, perf/test/design items fixed (report) |
| Towns pass 2: street graph, lots fronting streets, dirt streets + grass between lots, density gradient, landmarks, bridges + bank setback, debug-pillar toggle | ✅ (m4-town2-*); RoadStage diagonal crossings fixed |
| Draw budget at the 110 m town view: ≤ 150 draws (proposal; draws-vs-models series in one perf window) | ✅ 111–121 draws (window #6 series in report); forest 181: impostor-family merge with lighting (no tree model cap: variety, mmo-main 2026-11-07) |
| GPU budget (proposal, D23): desktop class (RTX 4070 Ti, 1080p) — terrain + water + props ≤ 6 ms p50 in every series view, so with characters (~4.5 ms on the street, AVATR) a frame stays ≤ 11 ms, ≥ 5 ms headroom in 16.6 ms; weak class (iGPU / entry discrete) — fits 33 ms (30 fps) at a higher LOD threshold t and a shorter view distance, settings chosen per class | 🔄 desktop measured 4.0–5.1 ms (window #6); weak class unmeasured: needs a weak device or a throttled-GPU run |
| Catalogue 41/42: pebbles, driftwood, white flax, `shore`; `style:fantasy` query; bridges; town kit (fences, gates, signposts, bench, lanterns) | ✅ + town size classes (m4-town3-*); shore not yet checked on screen |
| REMOVAL ITEM: delete `HexPropScaleFix` (×0.5 on Hex non-building props, `CatalogueDrivenPropSource`) as soon as ASSET publishes the re-curated Hex clutter scale; keep the per-role height-range filter as a permanent guard | ✅ removed with catalogue 46 (ScaleFix mechanism gone; height-range filter kept) |
| Terrain lighting (§7.1) | ✅ item 3 (AO + horizon, schema 3) ✅ (m4-ao-*); item 4 (sky / fog / day-night) ✅ (m4-sky-*); 4b ✅ grass + accents (m4-grass-*); item 1 RENDR ✅ + item 2 impostor merge ✅ (views 17–20 draws, from 127–143); item 6 roads as a terrain layer ✅ (m4-roads-layer-*); item 5 water ✅ (m4-water-before-after); next item 7 foundations. ⏸️ Parked (Loïc 2026-11-07, features first, perf only per milestone on request): the GPU timer reading (window #11 vsync-off pass 0.23–0.31 ms vs 4–5 ms in window #6, unexplained; RENDR draws are inside the timed span, adapter RTX 4070 Ti) and the skyfog=0 / grass=0 / A2C GPU A/Bs |
| DYNTR ask A (mmo-dungn, rnd-dynamic-terrain.md §5): terrain overlay in the bake | ✅ `ITerrainOverlay` (height per post with `PostContext`: base height, pad, road bed + distance, bordering water level; scatter clearing; dry-cell surface), folded into the post sampler after pads, roads and water, so every derived byte follows it; `WorldPlan.WithOverlay` view (own dressing caches), `BakeChunk(plan, cx, cz, overlay)`, `OverlayReachM` (210 m at defaults, a worst-case sum) + `OverlayDirtyChunks` (adds a whole POI when its pad is touched). Water is TERRA's: water posts never asked, wet-cell corners reverted, dry posts never below the water they border. `OverlayTests`: no-op = today's bytes, seams bit-identical, changes only inside the dirty set (also for a town-pad stamp on the 16 km world), wet bits and wet cells untouched at ±30 m |
| DYNTR ask B (web): revisioned chunks + reload (B1), prop thinning (B2) | ✅ `ChunkStreamer.chunkUrlFor` (overridable, read at request time) and `reload(cx, cz)`: refetch at the drawn LOD, old tile drawn until the upload (takes over its own tile when the atlas is full), issued before new chunks, after any in-flight request, retried after backoff, no-op when not loaded. `PropLayer.setThinning(fn, classes)` (multiplier per instance, asked only for the opted-in classes; null = no call) + `invalidate()`. Live: 5 reloads with 132 chunks loaded throughout; thinning halved grass/bushes east of a line, trees untouched, restored on null |
| CLINT asks 1–4 (doc/design/CLINT/README.md §3, §8): world view package, static bundles, `decodeChunk`, dev bundle | ✅ `@mmorpg/terra` (`TERRA/web`, `exports: ./src/index.ts`, Babylon/ASSET as peers like RENDR): `TerraWorldView.create({ scene, manifest, chunkBaseUrl, assetBaseUrl or catalogue, viewDistanceM, timeOfDay, grass, manageClipPlanes })`, `update(camera)`, `setTime`, `setViewDistance`, `setWorld(manifest, base)`, `groundAt`, `stats` (one reused object), `dispose()` (every layer now disposes: workers, kit groups, impostor pools, atlases, lights; late asset loads finish into nothing); `preferredEngineOptions`; no DOM listener or URL read inside (the editor's `?skyfog` / `?ao` became process-wide `terraFlags`). `loadManifest(base)` + `bundleChunkUrl(base, …)`: one layout for the static bake-all output and the dev host (`/api/bundles/<id>`). `decodeChunk`, `ChunkData`, `getBit`, `sampleGround` exported. The editor now builds on the view (no second composition); `?bundle=/world/<dir>` opens a static bundle served by the editor's Vite from `TERRA/generated/bundles/`. Dev bundle `dev-8k-seed1` (8 km, seed 1, default params, catalogue-75, 1024 chunks, 94 MiB; 2 towns + a road). D26 hook: optional `fetchBytes(url)` in the view options (kept across `setWorld`) and in `loadManifest(base, fetchBytes)`: chunk bytes fetched by the caller on the main thread, transferred to the worker, which only decodes; TERRA keeps the 15 s timeout and the backoff (live: 130/130 chunks through the hook; a rejecting hook backs off and recovers). 6 package tests (65/65) |
| Water rendering study | ✅ superseded by §7.1 item 5 (course, depth shading, foam, sky reflection) and the river-mouth fix after M4 |
| Editor fixes and features with Loïc (2026-11-07) | ✅ water noise at absolute world xz (the floating origin made ripples follow the camera); Water detail slider 1–4 (ripple octaves, finer foam); foam as a uniform depth band along the shore (blotches retired); LOD-border slivers on slopes: skirts at every LOD incl. 0 and shaded like their cell (rock tint, AO, cell normal), they read as bright dashed lines; LAN access (Vite on 0.0.0.0, asset serve proxied under /asset-serve, firewall rule TCP 5311 by Loïc); mobile UI (`editor/mobile.ts`: auto-detected or `?mobile=1/0`, panel drawer, perf/map toggles, thumbstick move, right-half drag look, ▲/▼ climb, walk/fly, 800 m default view): 60 fps on Loïc's phone |

### 7.1 Lighting step plan (M4 step 10, design first — mmo-main 2026-11-07)

Flat lighting is now the largest ugliness (mmo-main); Loïc listed lighting as a priority. **Order (mmo-main 2026-11-07:
visible quality first; 2026-11-07 after window #7: the town is over budget, 156 > 150, so RENDR integration moves up; 2026-11-07, Loïc via mmo-main: roads (item 6) right after RENDR, the ribbon being the most visible sticker left and DYNTR's wear needing the layer): 0 → 3 → 4 → 4b → 1 → 6 → 5 → 7 → 8 → 2 → 9.** Each visible item lands with its
tests and a before/after screenshot pair; one perf series in one window at the end. If an item turns out to need a shader
hook that is simpler on the multi-draw path, (1) moves up (decided with mmo-main).

| # | Item | Design | Acceptance |
|---|---|---|---|
| 0 | Quick look fixes | Pad grass takes the farm ring's ground, ring edge ±25 % noise; lanes end at a lot (trimmed / culled) | ✅ no pad disc; `EveryLane_EndsAtALot` (mutation-checked) |
| 1 | **Integrate the RENDR static multi-draw core** (`demo/MMORPG/RENDR`, `@mmorpg/rendr`; AVATR = author and steward since 2026-11-07, TERRA = consumer: agrees the static API, integrates after the visual items) | AVATR's pattern without skinning: templates sharing a class material merged into one mesh, one `WEBGL_multi_draw` call per pass, `gl_DrawID` → base + `gl_InstanceID` → instance texture (placement 4 texels, UV offset + tint 1). Pinned to Babylon 9.26.2 by test. AVATR switches when it chooses, parity green | Forest ground 181 → ≤ 70 draws, town ≤ 40; pixel parity vs the current path (max diff ≤ 1/255 outside the dither band); the grow path tested. 🔄 render/kit-draw.ts: kit meshes (all LODs) and grass on RENDR 0.1.2, one draw per texture atlas (texture transforms baked into template UVs); kit batches 58–71 → 5–6, views 127–143 → 72–76 draws; parity 0.000 % of pixels > 8/255 (m4-rendr-parity-ground); nothing dropped. ✅ with item 2: every view 17–20 draws (town 18–19, forest 20) (report "item 1", "item 2") |
| 2 | Impostor merge | Families packed into shared albedo/normal arrays; per-model impostor params (centre, radius, grid, yaws) as per-instance attributes | 47 impostor draws → ≤ 6; parity vs per-family impostors. ✅ render/impostor-pool.ts: every impostor (families + single assets) in one draw per atlas block (256 albedo / 128 normal layers, ASSET reader createImpostorAtlases, revision 57; seed 1 needs 742 + 112 layers, blocks open as variants are seen: 1–2 blocks, 48 MB each); per instance matrix + albedo layer (17 floats, as before), per asset a table (centre, radius, normal layer, error); impostor draws 56–57 → 1–2. Fixed on the way: the arrays are sRGB, and ASSET's shader decoded again (family impostors far darker than their meshes, mean 79/110/58 vs 86/128/73; now 86/129/73, m4-impostor-colour-before-after); alpha-to-coverage for all (the family path lacked it) |
| 3 | Terrain AO (contact + horizon) — **chunk schema 3** | Baked per post in C#: horizon angles in 8 directions within 96 m (u8 each, quantised sin), AO = mean open sky; contact darkening under props and buildings (footprint discs, soft 1.5 m falloff) folded into the AO byte. Border posts from global data (seam test extended). Shader: AO × ambient, and sun visibility from the horizon angle in the sun's octant (soft terrain shadows at any sun angle, no shadow maps) | ✅ seams bit-identical incl. AO/horizon (`AssertLightSeams`, 16 km); +9 B/post; m4-ao-before/after-{town,vista,street}. AO interpolated between posts (round contact shadows), sun term per facet; contacts in two channels (natural: multiplied, floor 0.62; built: strongest only, floor 0.78, buildings as yaw-oriented footprint rectangles); shade tinted to the sky ambient (`SHADE_COLOR`); thin wall-base line → item 7 (prop shader). GPU cost not measurable (window #7: on vs off within noise, `?ao=0` A/B switch); dusk shot rides with item 4 (time slider) |
| 4 | Sky, fog, day-night | Gradient sky dome (zenith/horizon/sun halo), height + distance fog whose colour is the sky's horizon at that azimuth (distant terrain melts into the sky), sun/ambient colour ramps over a day cycle (time slider) | No hard far-plane edge; fog matches sky at every time of day; ≤ +0.2 ms. ✅ One `terraSky(dir)` GLSL function drawn by the dome and mixed into by every fogged surface at its own view direction (Babylon's fog include replaced for materials carrying the `TerraSkyFog` plugin, registered on every Standard/PBR material; impostors call it too, they had no fog before); aerial + height fog plus the 0.6–1.0 view-distance band; one ramp keyed by sun elevation drives sky, sun/moon light, hemisphere, `SHADE_COLOR`, emissive water; time slider + `tod` URL key; `?skyfog=0` A/B switch. +1 draw (dome). GPU indicative +0.1 ms (vista 1.88 vs 1.74–1.77 ms, outside a perf window: formal number in the next window). m4-sky-{vista,town}-{day,dusk}, m4-sky-vista-night |
| 4b | **Near-camera ground cover** (mmo-main 2026-11-07: bare flat ground at street level is now the largest ugliness; vegetation is Loïc's priority) | A client-side layer, not baked: dense low-poly grass tufts within ~30–60 m of the camera, instanced (RENDR static path once integrated, thin instances until then), placed on a world-anchored jittered grid (stable under camera motion, no popping), seated on the walk sampler's triangles, biome-tinted from the ground colour, thinned by surface (none on dirt, roads, riverbed; sparse on farmland; dense on grassland / forest floor) and by distance through the keep rank. Models (ASSET sheets grass-4b-*, 2026-11-07): `grass_2_b` singlesided (42 tris) for the near ring < 15 m, `grass_2_a` (14 tris) for 15–50 m, `grass_1_b` (42 tris) as a sparse leafy accent, all in NEUTRAL variants (`mm.forest.grass_<m>_singlesided_neutral`, grey gradient row of the forest atlas) tinted per instance from the ground colour: convert to linear first (`toLinearSpace`), gain ~1.4, slightly greener than the ground on grassland. ASSET's ground-cover patches are published (catalogue 58: `mm.forest.ground_cover_{a..e}`, 1.2–3 m leafy rosettes, 36–54 tris, double-sided, class `ground_cover`); they join the layer as a sparser mid-size accent. Also published for the forest floor: leaf litter (catalogue 60/61, `class:litter`, `hue:autumn_orange` only: placed only where the biome's tree mix is autumn-coloured, via the palette or filtered on that tag, never in swamp) and ferns (catalogue 61, `class:fern`, 154–176 tris, upright; under canopy use the darker/bluer columns color2 emerald and color4 blue_green, color1 is nearly the ground green). Baked class or client layer is decided in 4b: the class byte has 3 free values (13 of 16 used) | Street and forest-ground views read as grass, not a flat colour; no popping in motion; CPU ≤ 0.3 ms/frame for the layer; draws ≤ +4. ✅ render/grass-layer.ts: 0.6 m world grid, 8 m tiles cached per chunk upload stamp; per surface a density, a clump strength (two-octave value noise, ~7 m clumps with ~half the ground bare at strength 1: farmland) and a blade height (0.3–0.75 m, forest floor 0.42 m, varied 0.6–1.2× per instance; the knight is 2.2 m); none on dirt/sand/beds/town ground/wet/roads. Accents on a 2.4 m grid from the chunk's trees (crown ≈ 0.35 × height): leaf litter under autumn trees only (`season:autumn` or autumn hues), ferns under canopy on forest ground (color2 / color4 via UV offset), ground-cover rosettes in the open on green surfaces only. 3D distance thinning with shrink-in (40 ranks) and a fade over the last 30 % of the radius. Motion check (pop metric, opt-in `popStats`): 0 instances appear above 30 % of their size at 7 and 30 m/s (max 29 %). CPU 0.079 ms/frame at 7 m/s (rebuild ≤ 1.6 ms), 0.026 idle. 2 600–3 200 instances, 5 draws, now 1–2 on RENDR (item 1). `?grass=0` A/B. m4-grass-forest-{before,after}, m4-grass-farmland-after. GPU number at the next window |
| 4c | Sky and night look (mmo-main critique of item 4, 2026-11-07) | Day sky: deeper zenith blue, pale haze only near the horizon, a faint sun glow by day (today it reads as overcast). Night: the moon as a visible bluish key light with facet contrast, a hash-based star field in `terraSky` (0 draws). Beyond the grass radius, check whether lighter per-facet colour jitter reads calmer than the 4 m speckle; re-check the grey contact smudges round buildings after the grass. Fog artefact (mmo-main, m4-grass-farmland-after): a green mountain ~1 km off dissolves into the sky with a smeared semi-transparent band near its crest: the band fog or the aerial term is reaching geometry that should still read opaque there (the floating-trees part is fixed: report, m4-fog-props-before-after). Leaf litter's pink/red leaves read as confetti: pick colours nearer the bark browns or tint with the ground like the grass. Town window glow later | 11:00 no longer reads overcast; night shows facet contrast and stars; +0 draws. ✅ (m4-4c-sky-night-lanterns): day zenith deeper, haze only near the horizon (gradient half way by ~10°), stronger sun glow; dusk band; night: hash star field and moon disc in the dome only (never in the fog), moon key light 0.35 → 0.55 over a weaker ambient for facet contrast; fog crest smear: distance band 0.6–1.0 → 0.8–1.0 of the view distance (aerial does the rest); litter tinted to two dry browns; lanterns (catalogue 75): `flags` merged into the kit class meshes, GlowPlugin adds albedo × R × night to the emissive (off by day), the nearest 4 lanterns get real point lights (render/lantern-lights.ts: fixed pool, sun + hemi + 4 = the materials' limit 6, asserted, no silent drop). Draws unchanged (18). Town window glow stays open (no asset) |
| 5 | **Water, rivers first** (mmo-main: stair-stepped banks near towns; grid-straight river courses) | River courses meander instead of running along a grid axis: the creek by town 1 runs dead straight along z for ~300 m, so its bank, AO, the road beside it and the dirt edge are all ruler lines (the "line" of m4-ao-after-street). Shoreline in the shader: water alpha/colour from depth (water − ground, per vertex, interpolated → sub-cell edge instead of a block edge), depth tint shallow → deep, a foam band at depth < 0.25 m animated by a scrolling noise; banks no longer cell-stepped. Sea on the same material | The COURSE is fixed, not only the shading (mmo-main 2026-11-07: grid-straight creeks are a world-quality bug): no river run straight along a grid axis for more than ~60 m (test over every river of the 16 km world); no visible cell steps at 300 m and ground level; foam edge continuous; parity tests updated. ✅ Course (C# WaterStage.Meander): the smoothed D8 course is resampled every 10 m and displaced by three incommensurate sines (amplitude 0.6 × width + 4 m capped at 0.45 coarse cell, wavelength 10 × width in [90, 200] m, 40 m taper at the ends), one more Chaikin pass, junction ends snapped onto their target's final course; surface still non-increasing. Longest straight grid-axis run over the 11 rivers of the 16 km world: 55 m (was ~300 m; test RiverCourseTests). Shading (water patch shader): per-post depth (water − ground) interpolated → sub-cell shoreline, shallow → deep tint, animated foam under 0.25 m, alpha fading at the shore, Fresnel sky reflection through terraSky with a rippled normal. Seam fixed: a dry water corner took its own block's level, so neighbouring blocks disagreed on a shared post (a crack and a depth jump along block edges); it now takes the highest wet level among its neighbouring posts, the same for every block, and water triangles follow the terrain's diagonal |
| 6 | Roads as a terrain layer (D25) | The `RoadRibbons` mesh retired. The road surface becomes a per-cell layer in the patch tiles (D24) drawn by the terrain shader: packed-earth colour, edges resolved finer than the 4 m facets (distance to the road centreline per fragment, noise-broken). Overlapping roads in one cell layer cannot double-draw, which covers the corridor merge. The same layer carries DYNTR's wear later (one road/wear layer). Bridges keep their decks | Road draw calls = 0 extra; no z-fighting; road edges read cleanly at 2 m with the 4 m facets (town-view screenshots). ✅ render/road-layer.ts: one world-space distance field (R8, 4 m texels, 16 MB at 16 km) from roads + lanes, distance to the road edge in 1/8 m steps, built per world (~ms); the terrain material samples it bilinearly per fragment (packed-earth colour before lighting, noise-broken edge, slight wear), overlaps merge (min), empty under bridge decks. RoadRibbons retired: town view 19 → 18 draws. Deviation from the wording: a world texture, not a per-cell layer in the patch tiles (same zero draws, far less plumbing); DYNTR wear (ask C) joins it as a second channel. ⏸️ Condition (mmo-main, recorded in D25): before ask C (wear, 2 m cells) or a 64 km world (256 MB per channel), the layer must stream (per-chunk tiles or a camera-centred clipmap, 2 m for the wear channel). m4-roads-layer-before-after |
| 7 | Prop contact + building foundations | Covered by #3's contact AO; buildings get a dark foundation skirt from the same AO | Buildings read seated, not pasted. ✅ (m4-foundations-before-after): building footprints (the contact-AO rectangles, 202 at seed 1) published in world.json `footprints`; the road texture's G channel holds the signed distance to the nearest footprint (same 4 m field, same build, same D25 streaming condition later); the terrain shader draws a dark rim at the wall base (~0.9 m, plus a faint 2 m falloff, halved on roads, nothing on water); building contact AO tighter and stronger (`BuiltFloor` 0.78 → 0.68, box falloff 5 → 3 m). The kit-mesh bottom darkening of the first pass was removed (redundant). 18 draws, unchanged |
| 8 | Distant-forest shimmer | Catalogue 49 (ASSET revision 40): edge dilation at every mip and A2C in the reader shader; TERRA's array variant calls `enableAlphaToCoverage`. ASSET measured −10/−9/−27 % shimmer at 100/300/800 m; the rest is inherent at ~16 px/tree. Pick then between TAA and a cross-fade to a canopy-mass layer beyond ~600 m (ASSET offers a per-biome canopy texture) | No pointillism at 300–1500 m in motion. ✅ closed, no code change (evidence): TAA rejected (Babylon's needs per-pixel velocity, which the patch / RENDR / impostor shaders do not write, or turns off while the camera moves, when shimmer shows); canopy cross-fade built and measured: far-band luminance flips per 0.25 m step 1.68 → 1.62 % (forest view) and 0.44 → 0.50 % (vista), i.e. no gain, plus blocky per-cell canopy patches on far hills: reverted. Supersampling 1 / 1.5 / 2× gave 1.67 / 2.25 / 1.36 % (render scale also moves the LOD switches: inconclusive). The residual matches ASSET's finding, inherent at ~16 px per tree after its A2C rebuild, which every TERRA impostor now uses (item 2) |
| 9 | Code review (high) after the step | — | Findings fixed and reported. ✅ 3 reviewers (draw paths, terrain + shaders + C#, editor shell); fixed: water dry corners on chunk edges (seam-safe neighbour set: along the edge only, corners none) and the reference water oracle brought to the shader's rule (per-post level, terrain diagonal); LOD-0 skirts in the oracle and the parity test; a `//` comment inside injected GLSL (+ a lint test over every exported GLSL string); mobile walk/fly wrapper overwritten by main; touch reset on blur / visibilitychange / lost capture; ▲/▼ counted separately; lantern lights one colour per lantern; non-albedo maps keep their own unbaked group; glow injection checked at compile; far grass optional; impostor failures counted and retried; meander weights sum to 1 (cap held) + wide-river and SnapJunctions tests; junction end surface meets the target; contact sort total order; per-bind light searches and allocations, per-instance subarray, popStats Map, lantern arrays removed; periodic noise lattice; comment drift and long lines. TS 56/56, C# 85/85 (report "item 9") |

Order rationale: M1 freezes the format and the seam invariant first, because everything later writes into it.
Real assets arrive at M4, when ASSET's curated scale and tags are most likely to exist.

## 8. Open points

1. **Facet size (`s`).** It *is* the look. I propose **4 m** as the default, with M1 screenshots at 2, 4 and 8 m for
   Loïc to pick. 2 m quadruples terrain triangles and bytes.
2. **Chunk size.** 256 m (64 cells) is proposed: small enough for streaming granularity, large enough for draw-call
   count. To be confirmed by the M5 latency numbers.
3. **World scale — decided, D15.** KayKit 1:1; reference figure Mannequin_Medium 2.20 m (shoulders ~1.7 m). Every
   per-pack factor defaults to 1 (City and Hex arrive pre-scaled from ASSET). Scale-dependent values are parameters
   sized against the KayKit figure and the dungeon's 4 m grid (road width, lot/house size, scatter spacing, max grade,
   walk eye height ~1.9 m); no real-world table. The 4 m post spacing matches the dungeon grid. Perceived world size is
   tuned with the continent size parameter.
4. ~~C# catalogue reader~~ **Decided:** ASSET ships it before M4; no stopgap in TERRA.
5. ~~MOTOR contract terms~~ **Decided:** `mmo-main` records with D7: f32 heights per post (world y), diagonal bit,
   hole bit, f32 water per post + wet bit. The y-as-world-height reading of D5 and the frame (East = +X, North = −Z,
   centre origin) become project decisions.
6. **float32 vs quantised u16 heights.** Decided by M5's streaming-bytes measurement; quantisation, if any, against a
   global datum.

### Needs sent to ASSET (via `mmo-main`), shaping rev 2

- **Tags:**
  - `class` on Forest / Hex nature / Resource props (tree, bush, rock, grass, flower, mushroom, stump, log);
  - `biome` affinity (temperate, boreal, arid, alpine, swamp);
  - `use` (`scatter`, `dressing`, `building`).
- **Footprint radius** and **scatter hints** (min spacing, slope tolerance, align-to-normal, yaw/scale ranges) per prop.
- **LOD1 / impostor for trees.** A KayKit tree is ~530 triangles: 50 k visible trees ≈ 26 M triangles, which is not
  viable without them.
- **The C# reader** (decided, before M4).

Forwarded by `mmo-main` on 2026-11-06.
