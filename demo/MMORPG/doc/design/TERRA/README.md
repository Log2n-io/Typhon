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
| 6 | **Roads** | A* grid (`GridM`, default 16 m) | Links = Gabriel graph over towns, pruned to MST + the shortest fraction of the rest (loops), routed in a **total order** (MST by length, then extras, ties by hash of the ids) because reused road cells get cheaper. A* 8-neighbour: cost = length × (1 + penalty·(grade/max)²) × reuse factor on existing road, impassable above `MaxGrade` and on sea/lake, a bridge cost on river cells. Window = max(param, ¾ of the link length), with a whole-world retry. Path → smoothed bed profile (pinned to pads at the ends) → Chaikin → a final **grade limiter** so no segment exceeds `MaxGrade`. Fortress spurs join the nearest road. Fine tier: bed cut/filled across the width, shoulders blended; pads win; bridges keep the river channel. **Rendered as one ribbon mesh** from the polylines (cells keep their biome: a 5 m road on 4 m cells reads as a diamond chain; `Surfaces.Road` stays reserved) | road polylines (double) + bed profile + bridge flags |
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
| Surface | u8 per cell: zone/biome surface id → ground colour, collision material later | 4 KB |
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
  - chunk load latency is measured request → first frame drawn.
- **Terrain mesh:**
  - **First implementation:** non-indexed triangles (3 vertices each, face normal, face colour from the surface byte)
    on the standard material. Simple and correct with lighting.
  - **Alternative if GPU memory says so:** indexed posts + flat normals in the shader (derivatives) + colour from a
    per-chunk cell texture (4 B/post instead of ~84 B/triangle).
  - **LOD:** stride 2ᵏ beyond rings (with hysteresis), with skirts against cracks. Collision is always LOD0, so a distant
    LOD changes nothing but pixels.
  - **Draw calls (D21: instancing first):** today one draw per chunk (115 at 3 km). M3 measures the draws-vs-distance
    series, then decides between merging distant LOD rings into fewer meshes and one instanced patch mesh per LOD with
    heights read in the vertex shader.
- **Props (D21):**
  - one thin-instance mesh per (asset, LOD level) for the WHOLE visible set, not per chunk group: draws stay flat as
    content grows (ASSET's forest reference: 50 k trees in 72–96 draws);
  - per-instance matrices relative to a floating group origin (D6), rebased in batches when the camera moves far;
  - each thin-instance mesh carries the bounds of its VISIBLE instance set, refreshed when the set changes: Babylon culls a
    thin-instance mesh, and fits directional-light shadows, by one box (AVATR pitfall);
  - never share geometry between two instance sets: Babylon 9.26 stores thin-instance matrices ON the geometry, and
    mesh.clone() shares it, so every clone would draw the last clone's instances (DUNGN pitfall). One mesh per (asset, LOD)
    built from the loaded geometry, or makeGeometryUnique() before setting a buffer;
  - an environment texture is set before metallic KayKit PBR props load (Hex/Dungeon metal renders black without one):
    the editor bakes its own sky + ground into a reflection-probe cube once, as AVATR does (no external HDR);
  - investigated next: one mesh per pack (KayKit packs share one atlas) with per-instance variant selection;
  - per-class draw distance (grass ≪ bushes < trees); every series reports draws AND GPU state changes per frame.
- **Water:**
  - a sea plane following the camera;
  - flat lake meshes per lake;
  - river cells as quads at the stored water height.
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

Each milestone ends with a report to `mmo-main`. Times are on Loïc's 7950X; fps on his GPU.

| # | Deliverable | Acceptance criteria (measurable) |
|---|---|---|
| **M0** Skeleton | Projects, host, editor shell, perf panel, flat chunks streamed, URL state | `dotnet build` + `npm run build` clean; the editor shows 16 km of flat chunks streaming around a fly camera; the perf panel shows all its fields; reloading a shared URL restores seed, params and camera |
| **M1** Elevation + format | Layer 1, chunk format v1, faceted terrain, LOD + skirts, walk camera, elevation overlay | **Seam test:** 16 km bake, every shared edge post (heights, and water posts from M2) compared byte for byte ⇒ **0 mismatches**. **Determinism:** two runs and serial vs parallel ⇒ identical sha256 per file. **Isolation:** chunk baked alone == chunk from a full bake. Seam and determinism runs are T2 (§6). **Frame:** the asymmetric-seed test passes. 16 km full bake time recorded |
| **M2** Climate, biomes, water | Layers 2–4 + overlays, water rendering | Automatic checks over 10 seeds: 100 % of rivers end in sea or a lake; river beds never rise downstream; lake levels flat and ≤ their rim; water posts pass the seam test; biome map has no single-cell islands after dithering. Screenshots: coast, mountains |
| **M3** POIs + roads | Layers 5–6 + overlays, pads, road beds | Over 10 seeds: all spacing constraints hold; the town road graph is connected; no road segment exceeds `maxGrade`; no road under water except bridges; road beds continuous across chunk borders (seam test extended to road cells). Screenshots: road, town site, lair site |
| **M4** Zones + scatter + dressing | Layer 7–8, placeholder boxes, then KayKit through `CatalogueDrivenPropSource`; per-chunk asset lists; town dressing | **Draws and GPU state changes measured first** as a series vs instance count (D21: one thin-instance mesh per (asset, LOD) over the whole visible set; draws must stay flat). Scatter isolation: instances of a chunk baked alone == full bake; 0 instances on water, roads or pads (check); **0 overlapping footprints** across classes (check); **ground contact** \|instance y − surface(x, z)\| ≤ 1 mm (check); per-chunk asset list == the set of assets its instances use; the density multiplier changes the drawn count with no regeneration. Screenshots: town, forest, vista |
| **M5** Measure + verdict | Benchmark runs, 64 km headless bake, report | All of [prototypes.md §2](../0MAIN/prototypes.md) acceptance: 16 km time, 64 km time and bytes, seam test, fps / draw calls / triangles / instances / view distance / chunk latency / memory at ground and at 300 m, max density at 60 fps, the 7 screenshots, verdict on size, density and view distance |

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
