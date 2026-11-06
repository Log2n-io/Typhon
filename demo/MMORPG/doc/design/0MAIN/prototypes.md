# Prototypes — TERRA, DUNGN, AVATR

**Date:** 2026-11-06
**Status:** Draft — briefs for the three prototype sessions
**Owner:** `mmo-main`

> Each prototype answers one question with evidence (measurements, screenshots, a report). When the answer is yes, the
> prototype is refactored into the real module of the map ([`0MAIN/README.md`](README.md)); until then it may cut corners, except
> the rules in §1.

---

## 1. Rules every prototype follows

1. **Assets come only from ASSET**: the catalogue + TS/C# readers, served by `asset serve`. No `C:\media` path, no
   hand-copied glTF. A missing asset or field is a request to `mmo-asset` (via `mmo-main`), never a local workaround.
2. **Own folder, own projects**: `demo/MMORPG/<ID>/` — C# under `<ID>/src`, web app under `<ID>/web` (Vite + TS +
   Babylon.js, same versions as SWG unless measured otherwise). No reference to another prototype.
3. **Generators in C# from day one** (TERRA, DUNGN): a library + a small ASP.NET Core dev host the web editor calls
   (`POST /generate {seed, params}` → bundle). This is the target architecture (L1 generators ship data, R3), so the
   validated prototype keeps its generator. AVATR is client-only.
4. **Babylon setup**: `useLargeWorldRendering` (D6), right-handed scene (D12), WebGL2, an on-screen perf
   panel (fps, frame ms, draw calls, active meshes, triangles, GPU memory estimate) — evidence, not impressions.
5. **Deterministic from a seed**; the seed and params are shown and shareable as a URL.
6. **Report**: `doc/design/<ID>/report.md` with the measurements, screenshots (`doc/design/<ID>/img/`), what worked,
   what didn't, and what the real module needs.
7. **Ports** (fixed, no clashes): `asset serve` 5300 · asset browser 5301 · TERRA host 5310 / web 5311 · DUNGN host 5320 / web 5321 ·
   AVATR web 5331.

## 2. TERRA — how big, how rich, how beautiful

**Question:** with KayKit assets, a faceted low-poly heightfield and Babylon.js, what world size, density and look can
we reach at a stable frame rate, and does procedural layering give believable geography?

**Scope**
- Layered generation (each layer toggleable and visible in the editor): continental shape + elevation (faceted
  heightfield, D1) → climate (temperature, moisture) → biomes → water (sea, lakes, rivers) → POIs (towns, lairs,
  fortresses, ruins) with spacing rules → roads between POIs (cost-based paths following terrain) → zones (meadow,
  forest, rock field, farmland) → scatter of KayKit props per biome/zone (trees, rocks, bushes, grass), roads and towns
  dressed from City Builder / Medieval Hex / Furniture packs.
- Chunked output (D5): chunk-local float32 vertices, double chunk origin; per chunk the list of assets it needs (§7.1
  streaming); seam invariant (D7) tested.
- Web editor: parameter panels per layer, regenerate, 2D map view (layers as overlays) + 3D fly camera + ground walk
  camera, chunk streaming around the camera.

**Acceptance (evidence in the report)**
- 16 × 16 km continent generated; generation time measured; 64 km generated once headless to prove the format (D3).
- Seam test: zero mismatched edge heights across all chunk borders.
- Measured at ground level and at 300 m altitude on Loïc's machine: fps, draw calls, triangles, instance counts, view
  distance, chunk load latency, memory; max scatter density that holds 60 fps.
- Screenshot set: town, forest, road, coast, mountains, lair, a vista.
- Verdict: recommended world size, density and view distance for the real game.

**Out of scope:** gameplay, collision code (only the data it will need), server integration.

## 3. DUNGN — can we generate dungeons from Kay's pack

**Question:** can the Dungeon Pack (283 pieces) be assembled procedurally into varied, coherent, walkable dungeons with
no visual gaps?

**Scope**
- Graph first: mission graph (start, rooms, boss, keys/locks, optional loops, secret) → spatial layout on a grid (rooms
  of templates/sizes, corridors, stairs/levels) → tile placement from ASSET `tile` descriptors (connectors, rotations) →
  dressing (props, lights, banners, barrels) → markers (spawn slots, loot slots, encounter triggers, entrance/exit).
- Themes (crypt, fortress, cave if the pack allows) selected by tags.
- Output: a dungeon bundle (tiles + markers + a walk grid for later PATHS).
- Web viewer: seed + params, top-down map, 3D orbit and first/third-person walk, overlay of the graph, connectors and
  markers.

**Acceptance**
- 100 seeds generated headless: zero connector mismatches, zero overlapping tiles, every room reachable from the
  entrance, every lock has its key before it (automatic checks).
- Size range demonstrated (small 5-room to large multi-level).
- Generation time per dungeon measured; fps while walking.
- Report: which pack pieces are missing for coherent dungeons (gaps the ASSET builder scripts must fill).

**Out of scope:** combat, AI, instancing on the server (realms come later).

## 4. AVATR — what fidelity can we reach

**Question:** with KayKit characters, their rigs and clips, and Babylon.js, how good can characters look and move?

**Scope**
- Assembly: every KayKit character (Adventurers, Skeletons, Mannequin, Mystery Monthly ones if rigged), parts swap,
  colour/texture variants, weapons and shields in `handslot` sockets.
- Animation: all clips bound by joint name (ASSET `animset`); locomotion blend space (idle/walk/run by speed, strafe,
  backward); upper-body layer (attack/cast while moving) with bone masks; additive hit reactions; transitions with
  cross-fade; root motion vs in-place decision.
- IK: foot placement on uneven ground (test slope + steps), look-at (head/spine), hand IK for two-handed weapons.
- Controller test bench: keyboard-driven character on a test terrain (not MOTOR — a throwaway kinematic mover).
- Crowd test: N characters animated (GPU skinning; compare with baked bone-matrix textures as in SWG) to find the
  count that holds 60 fps.

**Acceptance**
- Gallery of all characters × variants × weapons; every clip plays on both rigs without broken poses (automated: load
  all, sample frames, check no NaN/degenerate bones).
- Blend/layer/IK demo scenes recorded (GIF or video) with notes on artefacts.
- Crowd numbers measured (skinned vs baked) at 60 fps.
- Report: fidelity verdict, gaps (missing clips, rig limits, retargeting needs if we mix packs later).

**Out of scope:** networking, MOTOR, combat logic.

## 5. Sessions

| Session | Owns (writes only there) | First milestone |
|---|---|---|
| `mmo-asset` | `demo/MMORPG/ASSET/`, `doc/design/ASSET/` | A0 (ASSET §7) |
| `mmo-terra` | `demo/MMORPG/TERRA/`, `doc/design/TERRA/` | layer stack + editor on the v0 catalogue |
| `mmo-dungn` | `demo/MMORPG/DUNGN/`, `doc/design/DUNGN/` | graph → grid layout with placeholder boxes, then tiles once A3 lands |
| `mmo-avatr` | `demo/MMORPG/AVATR/`, `doc/design/AVATR/` | load + clip binding by joint name on the v0 catalogue |

`mmo-main` owns `doc/design/0MAIN/` (`README.md` = module map, `decisions.md`, this file), and arbitrates the ASSET contract. Every
session commits only its own folders, and only when Loïc gives the go.

Start order: `mmo-asset` first (A0 is small); the three prototypes start as soon as `asset index` + `asset serve` work.
DUNGN and AVATR can begin on raw v0 entries (tiles without connectors → DUNGN uses placeholders until A3).
