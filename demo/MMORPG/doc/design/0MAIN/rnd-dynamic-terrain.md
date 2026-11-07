# R&D — dynamic terrain: city flattening and worn paths

**Date:** 2026-11-07
**Status:** R&D proposal by `mmo-main` — for Loïc's review, then TERRA's design input
**Touches:** TERRA (formats, generator lib, shader), BUILD (city rules), SHARD (server systems, replication), PATHS, MOTOR (D7)

> Loïc's ask (2026-11-06): (1) player cities should be able to flatten the ground they stand on; (2) roads should
> emerge from foot traffic — grass worn away, then bare earth — and fade back to nature when abandoned. The terrain stops
> being static, but the dynamic part is rare (cities) or very slow (paths).

The two are different problems and get different mechanisms: **flattening changes geometry** (collision must change,
D7), **wear changes only appearance and scatter** (no geometry, no collision).

---

## 1. Principle: the baked world stays immutable

The TERRA bundle (D5, D7, D24) remains a pure function of `(seed, params, versions)`. Everything dynamic is an
**overlay** applied on top, keyed by the base bundle id. Consequences:

- Removing an overlay restores the original terrain **exactly** (abandoned city → the hill comes back).
- The base bundle stays cacheable forever (S3/CloudFront, D10); only overlays change.
- Seams stay bit-identical because every overlay is a function of global coordinates, like the base.

## 2. City flattening — terrain stamps

### 2.1 Model

A **stamp** is a persistent, realm-scoped Typhon entity:

| Field | Meaning |
|---|---|
| `id`, `order` | Stable application order (order, then id) |
| `kind` | `flatten` (to a target height), later `raise` / `lower` / `smooth` |
| `shape` | circle or rounded rectangle (centre in double, size, yaw) |
| `target_y` | Absolute height for `flatten` |
| `inner`, `falloff` | Full-effect region, then a smoothstep blend band to the untouched terrain |
| `surface?` | Optional surface override inside `inner` (plaza, packed earth) |

Effective post height = the base height, folded over the stamps touching that post in order:
`h ← lerp(h, target_y, w(d))`, with `w` = 1 inside `inner`, smoothstep to 0 across `falloff`. Computed in double,
rounded to float32 once (D4). The diagonal bit of every affected cell is re-chosen with the generator's own rule; the
surface byte is overridden where asked.

### 2.2 Who computes it — server re-bakes, client downloads (no twin)

R4 allows a single C#/TS twin (MOTOR). So the client **never** applies stamps itself:

1. A stamp is created/removed (BUILD's rules decide if allowed).
2. The server's TERRA library re-bakes only the affected chunks (base + stamps → new chunk bytes). Measured bake cost
   today: p50 22 ms/chunk; a 100 m city touches ~4 chunks.
3. Each chunk carries an **edit revision**; the realm replicates a small revision map (chunk → rev) — never chunks as
   spatial entities (TERRA §2 pitfall: use a non-spatial archetype or a realm-level map).
4. Clients see the revision change and fetch `chunks/<cx>_<cz>@<rev>.bin` (immutable name, CDN-cacheable), then
   re-upload that chunk's height/surface tiles — with the patch renderer (D24) this is a texture sub-update, no mesh
   rebuild.
5. Server-side MOTOR/PATHS read the same edited bytes, so collision stays identical on both sides (D7).

### 2.3 Interactions and rules (BUILD owns the rules, TERRA the math)

- **Water:** stamps may not overlap sea, lake or river cells (placement validation), so hydrology stays valid.
- **Roads:** road beds win over stamps (excluded from `inner`), or a city stamp absorbs the road segment inside it — to
  decide with BUILD.
- **Scatter:** the re-bake re-runs scatter for those chunks; instances inside `inner` are cleared (trees and rocks
  removed for the city), falloff keeps ground contact on the new surface (§3.2 checks still apply).
- **Limits:** max |Δy| (e.g. 6 m), max slope across the falloff band (walkable), stamp count per city; all parameters.
- **Persistence:** stamps are durable Typhon entities; re-baked chunks are a cache keyed by `(bundle id, chunk, rev)`.

### 2.4 Cost

Rare events, a few chunks each: re-bake ≈ 0.1 s CPU on the server, ≈ 100–400 KB download per nearby client, one tile
upload. Negligible.

## 3. Worn paths — a wear field

### 3.1 Model

Per realm, a **wear value** (u8) per 2 m cell (Loïc, 2026-11-07; half the D18 facet size), stored sparsely: only chunks
that have ever been walked hold a 128 × 128 tile (16 KB).

- **Accumulation (server, authoritative):** every second, each moving walker (players, NPCs, bots; mounts weigh more)
  adds Δ to its cell and a small kernel around it (path width ~1.5–2 m). 2 048 walkers = 2 048 increments/s: trivial,
  and a natural Typhon workload (continuous aggregation over thousands of movers).
- **Decay ("nature comes back"):** every few minutes, wear decreases, slower than it grows (hysteresis), so a path needs
  sustained traffic to appear and lingers for days of game time after abandonment. Time constants are parameters.
- **States** for rendering: grass (low) → trampled grass → bare earth → packed dirt (high).

### 3.2 Replication — slow and lossy (appearance only)

Wear never affects collision, so it needs no determinism and no per-tick replication:

- Every 30–60 s, the server marks chunks whose wear **state** changed; the realm replicates their revision; clients in
  range fetch the tile quantised to 2 bits/cell (4 KB/chunk) by HTTP, like chunks.
- On join, the client fetches the current tiles of nearby chunks.

### 3.3 Rendering

- The wear tile is one more u8 layer in the patch scheme (D24): the terrain shader blends the facet's ground colour
  toward trampled/earth/dirt by wear (or drives the splat weights if texture splatting lands later).
- **Grass and small bushes are filtered client-side** by wear using their existing keep rank (§3.2 of TERRA): an
  instance is hidden when `rank < f(wear)`. No re-bake; trees untouched.

### 3.4 Generated roads and emergent paths

Generated roads keep their geometry (graded beds). Wear adds **emergent** paths on top. Optional: minor generated paths
start at moderate wear and fade if nobody uses them — Loïc's "nature comes back" applied to the generator's own output.

### 3.5 Uses beyond looks

PATHS can lower the cost of worn cells (NPCs and bots follow desire paths); telemetry gets a heat map of traffic for
free; BUILD can read wear to suggest city plazas or market sites.

## 4. Ownership

| Part | Owner |
|---|---|
| Stamp math, re-bake, chunk revisions, wear tile format, shader layers | TERRA (library + bundle contract) |
| Stamp rules (who, where, limits, cost, removal on abandonment) | BUILD |
| Wear accumulation/decay system, revision maps, replication | SHARD (+ each module's `.Ecs` adapter, R2) |
| Worn-path costs | PATHS |
| Collision on edited chunks | MOTOR (reads the same bytes, D7) |

## 5. Prototype plan (in TERRA's editor and dev host, before any server exists)

1. **Stamp tool:** place/remove a flatten stamp in the editor → the host re-bakes the affected chunks with a new
   revision → the editor re-fetches and re-uploads them. Checks: seams bit-identical on edited chunks, removal restores
   the base bytes exactly (sha), ground contact of re-scattered props, walk sampler on the new surface, falloff slope limit.
2. **Wear simulator:** the host simulates N walkers (along roads, between POIs, random wanderers) at accelerated time,
   accumulates/decays wear and serves tiles; the editor shows paths forming and fading, grass thinning. Measure tile
   bytes, update rate, and the visual result in screenshots/recording.

## 6. Open questions for Loïc

1. ~~Wear resolution~~ — **decided (Loïc, 2026-11-07): 2 m cells** (128 × 128 per chunk; 16 KB raw, 4 KB at 2 bits/cell).
   Finer than the 4 m geometry: the shader blends wear per pixel inside a facet.
2. ~~Time constants~~ — **decided (Loïc, 2026-11-07): two live profiles.**
   - demo: a path forms in 10–15 min with ~20 walkers and fades in 1–2 h;
   - live: it forms in 2–3 h of steady traffic (trampled grass after ~20 min) and fades in 3–7 real days.
3. ~~Flattening near water~~ — **decided (Loïc, 2026-11-07): middle rule.**
   - `inner` never covers water cells;
   - `target_y` ≥ water level + 0.5 m;
   - the falloff stops at the water's edge.
   Docks and piers are buildings.
4. ~~Sinking~~ — **decided (Loïc, 2026-11-07): appearance-only.** Geometry posts are 4 m apart, so a 2 m path cannot dip.
   Roads are texturing too, never extra geometry (D25).
5. **Decided (Loïc, 2026-11-07): `mmo-dungn` prototypes §5** (stamp tool + wear simulator), with the open parameters exposed.

## 7. Future feature: player cities and player roads (Loïc, 2026-11-07; not scheduled)

The DYNTR prototype proved both mechanisms, and Loïc keeps both. The game feature built on them, to do later:

1. **Declare a city.** A player marks an area as a city. A flatten stamp levels the ground (§2) and its inner area clears
   the scatter (trees, rocks, bushes).
2. **Connect it by road.** Player roads join the existing road graph: new segments, plus crossroads where they meet
   generated or player roads. A road segment is a shape overlay, like a stamp. It drives the D25 road surface layer
   (texturing, never geometry), an optional gentle grading of the bed (a stamp kind), and the exclusion of instances
   inside its corridor.
3. **Ignore, never delete.** Baked chunks stay immutable (§1). An instance inside a city or road shape is ignored: not
   drawn, no collision. The rule is a pure function of the shape and the instance's stored position, so it needs no
   instance ids and survives re-bakes. Removing the city or road restores everything.
4. **Every system acts on the same rule:**
   - render: the client hides instances through TERRA's per-instance visibility hook and draws the road layer;
   - collision: MOTOR applies the same exclusion identically on client and server (D7);
   - pathfinding: PATHS uses the new walkable ground, with roads cheaper (§3.5);
   - gameplay: BUILD owns the rules (who, where, limits, cost, abandonment), SHARD replicates the overlay revisions.
5. **One-off changes are separate.** Felling one tree or mining one rock is not a region. That needs **stable instance
   ids** (derived from the scatter candidate, so a re-bake that doesn't move a tree keeps its id) and a sparse
   server-side removal overlay (Typhon entities for modified instances only, with optional regrowth). The ids are the one
   piece worth adding early: changing the chunk format later costs more.

Owners when it starts: TERRA (overlay math, road layer, stable ids, visibility hook), BUILD (rules), MOTOR (collision
exclusion), PATHS (costs), SHARD (replication).
