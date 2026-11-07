# 09. DUNGN kit gaps: what ASSET can do

**Status:** secret door B item ✅ revision 51 (catalogue 64, `mm.dungeon.wall_secret`); broken ceiling ✅ revision 52 (catalogue 65); pit edge ✅ revision 53 (catalogue 67); diagonal wall ✅ revisions 54–55 (catalogue 69, OBB colliders): all B items done; High items ✅ revision 38 (catalogue 47); DUNGN's picks ✅ revision 43 (catalogue 53: secret-door stopgap, crypt set + sarcophagus, mine tags, ceiling beams), cave walls ✅ revision 44 (catalogue 54); B items on Loïc's list. (2026-11-07) Source: DUNGN `README.md` §10.4 (from `report.md` §5).

Every gap gets one of three answers, cheapest first:

- **E (existing):** curation or metadata on assets the collection already has. No new bytes beyond descriptors.
- **D (derived):** the derived-asset pipeline (`curation/derived.json`: rescale, UV recolour, merge, turn, sink) or a
  measured mesh split. No modelling, no go needed (Loïc's rule: derived assets don't need a go).
- **B (Blender build):** new geometry. **Needs Loïc's go** before any work.

## Proposal

| Gap (DUNGN priority) | Answer | What ASSET does | Effort |
|---|---|---|---|
| Raised portcullis (High) | **D** | Split `wall_gated` into `wall_gated` (frame) + a child node `wall_gated_portcullis`, like `wall_doorway`'s leaf: the bars are separate mesh islands, so the split is by connected component, keeping the islands inside the measured opening (the revision-35 `door` box: x −1.5..1.5, up to 2.94 m). Descriptor: `opening_part: {node, motion: lift, travel_m: 2.9}` (a portcullis lifts by the opening height) | ~1 h |
| Door leaf hinge (High) | **E** | Measured, not guessed: `wall_doorway_door`'s node origin IS the hinge (KayKit pivots the leaf there: x −0.82, on the frame's −x jamb), axis +Y. Descriptor: `opening_part: {node, motion: swing, hinge: [x, y, z], axis: [0, 1, 0], open_deg: [-90, 90]}`; the consumer picks the swing side (faces: both). Same block as the portcullis, one contract for both | ~30 min |
| Secret door (Medium) | **B** (or a stopgap E) | A pivoting wall panel needs geometry cut out of `wall` (a hole and a panel with thickness): ~45 min in Blender. **Stopgap now (E):** `wall_cracked` marked `secret_door_candidate` with a `door` collider over its middle 2 m and a `slide` part = the whole piece (the wall sinks into the floor), so DUNGN can wire secrets before the B item | B 45 min · E 20 min |
| Cave walls (Medium) | **D** | Merge rules over the forest rocks: tall slabs (`rock_1_n..q`, 4–4.6 m, 2–2.8 m wide) placed along a 4 m half-edge = `mm.forest.cave_wall_{a,b,c}` (straight), one big boulder = `cave_joint` (vertex), colour variants follow (grey, warm grey, blue grey, tan). Tile blocks measured by the existing pipeline (covers rasterised from the mesh, walls `walk: blocked`), colliders from the structure raster. Floors: the dungeon dirt floors already exist. Risk: rocks overhang the 1 m wall band; I would clip the layout so `joint_overlap_m` stays 0.5 and check covers on the sheet | ~2 h |
| Crypt props (Medium) | **E** + **D** | Curate the Halloween set as `theme:crypt` (+ `class` and the dungeon `use:` slots): `coffin`, `coffin_decorated`, `crypt` (a vault building), `bone_a/b/c`, `ribcage`, `skull`, `skull_candle`, candles, `shrine_candles` (= the altar), `plaque_candles` (wall mount), `grave_*`, `gravemarker_*`, `floor_dirt_grave`; Mixed Bag chains (`chain_hanging_*`, `chain_shackle`, `chain_anchor`). Sarcophagus = **D**: `coffin` recoloured onto a grey stone swatch (UV remap), check on the sheet | E 45 min · D 30 min |
| Mine-theme tags (Low) | **E** | Add `theme:mine` to the props that fit a mine (rough tables, benches, crates, barrels, the scaffold set already has it); DUNGN names the roles it misses (banners, beds, bookcases): a mine has none of those by design, so I would only tag what fits and let the recipe drop the rest | 20 min |
| Ceiling variants (Low) | **E** (beams) · **B** (broken) | Beams: the dungeon `scaffold_beams_connected` / `scaffold_beam_wall` already span a cell at the right height: add `use:ceiling` + a ceiling anchor. Broken ceiling: B | E 20 min |
| Pit / chasm edge (Low) | **B** | No edge piece exists; the open grates are the only holes | — |
| Diagonal walls (Low) | **B** | A turned `wall` would need 4√2 = 5.66 m of length: stretching the bricks 41 % shows; a proper 45° wall and 135° joint are modelling work | — |
| Composite stairs (Low) | DUNGN side | Nothing for ASSET: the `stairs_modular_*` pieces and their revision-35 colliders (ramp on the centre piece, walls on the sides) are published | — |

## Order I propose

1. **High, E/D:** door hinge + portcullis split, one `opening_part` contract (≈ 1.5 h, one revision).
2. **Medium, E/D:** crypt curation + sarcophagus, then cave walls (≈ 3 h, one or two revisions).
3. **Low, E:** mine tags, ceiling beams (≈ 40 min, folded into the crypt revision).
4. **B items** (secret door 45 min, broken ceiling, pit edge, diagonal walls): wait for Loïc's go. The secret-door stopgap
   (E) can ship in step 1 if DUNGN wants secrets before the B item.

## Contract sketch: `opening_part`

On a piece whose `tile.opening` is `door` or `gate`, the moving part as its own node:

```json
"opening_part": {"node": "wall_doorway_door", "motion": "swing", "hinge": [-0.82, 0, 0], "axis": [0, 1, 0], "open_deg": [-90, 90]}
"opening_part": {"node": "wall_gated_portcullis", "motion": "lift", "travel_m": 2.9}
```

Asset frame, metres. The revision-35 `door` collider is the part's closed volume; open = no collider there (the
consumer removes it, or moves it with the part). `motion: slide` (secret wall: down into the floor) uses `travel_m`
and an `axis`.
