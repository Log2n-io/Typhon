# ASSET — KayKit pack scales

**Date:** 2026-11-06 · **Status:** Measured; reference height pending Loïc · **Owner:** `mmo-asset`
**Reproduce:** asset browser `http://127.0.0.1:5301/?scale=<pack>` (mannequins next to the pack, smallest to tallest,
1 m grid; heights listed in the side panel). Numbers are the catalogue's bounds, glTF metres, as shipped.

## Evidence

| Pack | Typical sizes | Next to Mannequin_Medium (2.20 m bind pose) | Reading |
|---|---|---|---|
| `dungeon` | wall 4 × 4 × 1, floor tile 4 × 4, door 4.0, chair 1.23, keg 2.05 | doors twice the character | **character scale** (4 m grid) |
| `forest` | trees 4.1–10.8, rocks 0.5–3.4, hill blocks 2 / 4 m | believable | **character scale** |
| `furniture`, `restaurant`, `proto`, `resource`, `holiday` | chairs 0.5–1.3, doors 2.8–4.0, barrels 1.0–1.7 | consistent with the dungeon | **character scale** |
| `city` | building_a 1.65, building_h 3.05, road tile 2 × 2 | a whole house is shorter than the character | **miniature, ≈ ×4–5** |
| `hex` | castle 3.98, tavern 1.40, home 0.93, barrel 0.21 | a tavern reaches the character's chest | **miniature, ≈ ×4–5** |

Characters (chibi proportions, bind pose): Mannequin_Medium 2.20 m, Knight 2.54 m, Mannequin_Large 3.98 m,
Barbarian_Large 4.14 m. Front = +Z confirmed: in the scale view (camera on +Z) the mannequins face the camera.

Screenshots: [dungeon](img/scale-dungeon.jpg) · [forest](img/scale-forest.jpg) · [city](img/scale-city.jpg) ·
[hex](img/scale-hex.jpg).

## Proposal

- KayKit authored the character packs and most "Bits" packs together at one scale, so **that scale is the world
  scale**: factor 1 for `dungeon`, `forest`, `adv`, `skeletons`, `furniture`, `restaurant`, `proto`, `resource`,
  `holiday`, `rpgtools`, `weapons`, Mystery Monthly.
- **`city` and `hex` get a curated factor** (first estimate ×4.5, to be set by eye in the scale view against a door
  height), applied at curation so the published GLB is at world scale and readers never rescale.
- **Reference height**: keep KayKit's characters as they are (Mannequin_Medium 2.2 m tall, ~1.7 m to the shoulders
  under the oversized head) rather than shrink the world to a 1.65 m character: shrinking would turn the dungeon's 4 m
  grid into 3 m and every other pack with it, for a stylised figure whose head is a third of its height. Gameplay
  sizes (MOTOR's body, D7) follow the chosen character, not the reverse.

## Decision (Loïc, D15, 2026-11-06) and result

**KayKit 1:1**: characters as shipped, factor 1 for every pack authored at character scale; curated factors only for
`city` and `hex`, set in the scale view against door height and baked at curation (ASSET_FORMAT revision 2, catalogue
5). Door target **~2.8 m**, the smallest door in the character-scale packs (restaurant, proto: 2.8–4.0 m), for a
2.20 m Mannequin_Medium.

| Pack | First estimate ×4.5 | Factor set | Door next to Mannequin_Medium | Typical buildings |
|---|---|---|---|---|
| `city` | door ~1.7 m | **×5.3** | ~2.7 m | building_a 8.7 m, building_d/g 15.7 m (3–4 storeys) |
| `hex` | door ~1.2 m | **×8.9** | ~3.0 m | home_a 8.3 m, home_b 11.4, tavern 12.4, blacksmith 8.8, castle 35 m |

Door heights are read off the screenshots against the mannequin standing beside them (±10 %); a per-asset override
in `curation/scale.json` can correct any outlier. Screenshots: [city](img/scale-city-door.jpg) ·
[hex](img/scale-hex-door.jpg).
