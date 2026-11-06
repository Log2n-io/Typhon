# ASSET — Hex buildings: assessment for towns

**Date:** 2026-11-06 · **Status:** Assessment for Loïc's decision · **Owner:** `mmo-asset`
**Question:** are the Medieval Hexagon buildings (scaled ×8.9 to world size, D15) good enough as town buildings, and how
do they compare with the alternatives?

## 1. Fidelity at world scale

Screenshots (asset browser, Mannequin_Medium 2.2 m and Mannequin_Large beside them):
[gameplay camera, 14 m](img/hex-gameplay-14m.jpg) (Dungeon `wall_doorway`, Hex `building_home_a`) ·
[80 m](img/hex-80m.jpg) (home, tavern, tree) · [door check](img/scale-hex-door.jpg).

| Measure | Hex `home_a` / `tavern` / `church` | Dungeon `wall` / `wall_doorway` (character scale) |
|---|---|---|
| Texel density | **7.3 / 6.6 / 5.7 texels per metre** | 22.6 / 25.6 |
| Triangle density | **2.5 / 2.6 / 2.0 per m² of surface** | 10.2 / 18.5 |
| Triangles | 1 011 / 2 992 / 1 601 | 494 / 1 068 |

- **At the gameplay camera (5–15 m) the scale shows**: walls are large flat faces, trims and beams are thick, the door
  planks are fat compared with the Dungeon door beside it. 4× fewer texels and 4–7× fewer triangles per metre. The
  palette atlas hides most of the texel loss (flat gradient cells stretch well); the geometry coarseness is what reads.
- **At 50–100 m they read well** and cohesively with the forest and the characters: same KayKit look and palette.

## 2. Practical issues

- **No hex plinths**: top views of 9 buildings show rectangular stone/wood foundations; the hex tiles are separate
  assets. Nothing to strip; TERRA's flattened pad suits them.
- **Doors** ~3 m beside the 2.2 m character (scale set for that, D15).
- **No interiors**: solid shells. An enterable building would need a separate interior (an instanced realm, D2).
- **Footprints** 7–18 m, rectangular or L-shaped; triangles 1–3 k at LOD0 (the LOD pipeline applies as for props).
- **Variety**: 30+ types but **two house models** (`home_a`, `home_b`) × 5 roof colours.

## 3. Coverage

Present: home ×2, tavern, blacksmith, market, townhall, church, shrine, barracks, archery range, stables, workshop,
lumbermill, mine, grain/farm, windmill, watermill, well, tower ×2 + base, watchtower, castle, docks, shipyard, bridges,
stage ×3, tent, scaffolding, destroyed. Town walls, gates, fences.
Missing: interiors; more house variants (row houses, cottages, two-storey shops); an inn/bank/temple distinct from the
church; anything below the "landmark" level (sheds, outhouses, stalls).

## 4. Alternatives, same criteria

| Option | Fidelity at 5–15 m | Interiors | Coverage | Cost |
|---|---|---|---|---|
| **Hex as is** (curated + LODs) | coarse (above) | none | 30+ types, 2 houses | **~0.5 day** (tags, LODs, colliders later) |
| **(a) Modular kit** from character-scale pieces: Dungeon walls / doorways / windows / floors / stairs (4 m grid) + a **roof kit** (missing in KayKit; Holiday's gingerbread roofs prove the 4 m-grid geometry but are candy-styled) | matches characters and dungeons (22–26 texels/m) | **yes**, seamless or instanced; DUNGN's tile assembler can build them | any footprint, stone/timber; looks repetitive without facade variety | roof + facade builder scripts ~3–4 days; then each building is data (a layout), not modelling |
| **(b) Other packs** | — | — | **none**: no character-scale medieval house in the collection (boardgame buildings 1 m; Halloween has fences and gates only; Holiday is gingerbread) | — |
| **(c) Builder-script buildings** in Blender (SWG way: one re-runnable script per building) | as good as we make it | yes | what we build | ~1–2 days per building type with LODs and colliders: 10 types ≈ 2–3 weeks |

## 5. Recommendation

**Hex buildings now as exterior town dressing, a modular kit later for enterable buildings.**
- Curate the Hex buildings (tags `class:building`, `building:*`, LODs): ~0.5 day. They fill TERRA's towns at the
  distances that matter for its M4/M5 measurements, in the KayKit look, at once.
- Accept the close-up coarseness for now; it is the gap the modular kit closes.
- When gameplay needs interiors (taverns, shops, quest buildings), build **option (a)**: a roof kit + facade pieces by
  builder script on the Dungeon pack's 4 m grid, assembled by DUNGN's tile logic. ~3–4 days, then buildings are data.
- Option (c) only for a few landmark buildings that need a unique look.

Decision needed from Loïc: Hex now (yes / no), modular kit later (yes / no).
