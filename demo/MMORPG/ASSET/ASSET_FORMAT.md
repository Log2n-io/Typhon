# Asset format

The contract between the ASSET pipeline (`scripts/asset.py`) and everything that reads its published set: the TS reader
(`reader-ts/`), the C# reader (later), and through them TERRA, DUNGN, AVATR, RENDR, SHARD, MOTOR.

**Format revision 10** (2026-11-06). Every change to what is published gets a revision and an entry in the
[changelog](#changelog) **before** it is published. A consumer that knows revision N reads the entries after N and
nothing else. Design and scope: [`doc/design/ASSET/README.md`](../doc/design/ASSET/README.md).

---

## 1. Rules for readers

1. **`schema` is the breaking-change number**, carried by every JSON file and counted per kind of file: **1** for the
   catalogue and its pointer, **1** for descriptors. It changes only when a field is removed, renamed, changes type or
   changes meaning. **Refuse a file whose `schema` you do not know.**
2. **Additive changes keep `schema`**: a new optional field, a new array, a new enum value. **Ignore fields you do not
   know.**
3. **Do not guess unknown enum values** (`kind`, a tag namespace, …): skip that entry and log it. Never fall back to a
   default meaning.
4. **Arrays have a fixed arity and order, listed here, forever.** A vec3 is 3 numbers, an AABB two vec3. New data is a
   new *named* field.
5. **Absent and empty are the same** for optional arrays: a missing one is `[]`.
6. **Never build a file name yourself.** Use the names the catalogue gives (`glb`, `descriptor`, `textures`).
7. **Never read the KayKit collection, a source path or a raw glTF.** `source` fields are provenance, not addresses.

## 2. Frames and units

- **Everything is in the glTF frame**: metres, **+Y up, right-handed**, values asset-local (origin = the asset origin;
  the placement's transform applies on top). Same frame in the GLB and in the descriptor.
- **Readers use the data verbatim** (D12): every Babylon scene sets `scene.useRightHandedSystem = true` before loading
  anything; no reader mirrors anything.
- **Front = +Z** (glTF convention): an asset's front, a character's facing, a door side. Revision 1 does not verify it
  per asset (`processed: false`, §6); a curated descriptor that differs says so in `forward`.
- **Quaternions** `[x, y, z, w]`. **AABB** `[[minX, minY, minZ], [maxX, maxY, maxZ]]`.
- **World scale** (revision 2, D15): every published asset is at world scale; **readers never rescale**. KayKit is
  1:1 (characters as shipped, Mannequin_Medium 2.20 m) except the miniature packs, which curation scales so a door
  is ~2.8 m: `city` ×5.3, `hex` ×8.9 (`curation/scale.json`). The factor is baked in the GLB as a root node named
  `kk_world_scale` holding the source scene, and the descriptor's bounds, triangles and placement data are measured
  after it. `source.scale` records it (absent = 1).

## 3. Files (one flat folder)

Served by `asset serve` (local, port 5300) and later by S3 + CloudFront (D10). Same names everywhere.

| File | Mutable | Content |
|---|---|---|
| `catalogue.json` | yes | Pointer to the latest catalogue (§4.1). The only mutable name |
| `catalogue-<version>.json` | no | The published set (§4.2). What a server pins and announces |
| `<id>-<rev>.json` | no | Descriptor (§5) |
| `<id>-<rev>.glb` | no | Render (§6) |
| `<texture id>-<rev>.png` | no | Shared texture (a pack atlas), referenced by relative URI from GLBs |

**Revisions** are integers decided by the ASSET owner and bumped by hand in `revisions.json`: a new asset or texture
starts at 1; any change to its published bytes is a new revision, announced to the consumers (§8). **A published name
never gets new bytes**: the publisher refuses to overwrite one ("Unbumped"), so every name but `catalogue.json` can be
cached `immutable`. A shared texture's new revision means a new revision of every GLB that names it.

## 4. Catalogue

### 4.1 Pointer (`catalogue.json`)

```json
{ "schema": 1, "version": 3, "catalogue": "catalogue-3.json" }
```

Tools and development builds follow it. A server pins a `version` and announces it; a client then loads that
catalogue directly, so a new publish never changes what a connected client sees.

### 4.2 Catalogue (`catalogue-<version>.json`)

```json
{ "schema": 1,
  "version": 3,
  "format_revision": 10,
  "assets": {
    "<id>": { "rev": 1, "kind": "prop", "tags": ["pack:forest", "variant:color2", "kind:prop"],
              "descriptor": "<id>-1.json", "glb": "<id>-1.glb", "textures": ["kk.forest.forest_texture-1.png"],
              "triangles": 412, "bytes": 23180, "bounds": [[-0.6, 0.0, -0.6], [0.6, 1.9, 0.6]] } },
  "textures": {
    "<texture id>": { "rev": 1, "file": "<texture id>-1.png", "bytes": 1813, "width": 256, "height": 256 } },
  "sha256": { "<file name>": "<64 hex digits>" } }
```

- `version`: positive integer, +1 each time the published set changes; a publish that changes nothing writes nothing.
- `format_revision`: the revision of this document the catalogue follows.
- `assets.<id>`: enough to **query and budget without opening a descriptor**: `kind`, `tags` (§7), LOD0 `triangles`,
  GLB `bytes` (textures not included: they are shared, see `textures`), render `bounds` (AABB, §5).
- `textures`: every shared texture any GLB of this catalogue references, with its size in bytes and pixels.
- `sha256`: one entry per descriptor, GLB and texture named: the bytes that name was published with. A reader may
  verify; it is not required to.
- `scale` (revision 3, optional): the curated world-scale factor baked in the GLB (§2); absent = 1. Informative.
- `footprint_m` (revision 3, every `prop`): radius in metres on the ground plane (XZ), about the asset origin, of the
  smallest origin-centred circle holding every LOD0 vertex, at world scale. Measured. It is the full visual extent
  (a tree's canopy), not what blocks movement.
- `scatter` (revision 3, `use:scatter` props only): placement hints
  `{spacing_m, slope_max_deg, align_normal, yaw_deg: [min, max], scale: [min, max]}`.
  - `spacing_m`: the **floor** on the distance between two instances; a placer may only raise it. It means physical
    non-overlap of what blocks (trunk, rock body), not of canopies, which interpenetrate in a dense forest. Until
    colliders with roles are published it is a per-class value (tree 2.5 m, grass 0.5 m, bush and rock 2 ×
    `footprint_m`, at least 0.8 / 0.3 m); a later revision moves it to the collider radius.
  - `slope_max_deg`: steepest ground the asset may stand on. `align_normal`: tilt to the ground normal, or stay
    vertical. `yaw_deg`: random yaw range in degrees.
  - `scale`: random uniform scale range **relative to the published size** (already at world scale); the placer
    computes ground contact after yaw, scale and normal alignment.
- Size today: 2.8 MB (catalogue 7), 4 519 assets. Split per pack if it becomes a first-load cost (open point).

## 5. Descriptor (`<id>-<rev>.json`)

### 5.1 Common fields

| Field | Type | Content |
|---|---|---|
| `schema` | int | 1 |
| `id`, `rev` | string, int | As in the catalogue |
| `kind` | enum | `prop`, `character`, `animset` in revision 1. Reserved, not yet published: `building`, `tile`, `weapon`, `item` |
| `pack` | string | KayKit pack id (§9) |
| `processed` | bool | `false`: the GLB is the source as shipped (§6). `true` once the curated pipeline made it |
| `frame` | string | `"glTF: metres, +Y up, right-handed"`, informative |
| `tags` | string[] | As in the catalogue |
| `source` | object | `{collection, file, duplicates[], license, scale?}`: provenance only (rule 7). `duplicates`: other paths of the collection with identical content, folded into this asset. `scale` (revision 2): the curated world-scale factor baked into the GLB (§2); absent = 1 |
| `render.glb` | string | GLB file name |
| `render.bytes` | int | GLB size |
| `render.triangles`, `render.vertices`, `render.draw_calls` | int | LOD0, over every mesh instance of the scene; `draw_calls` = primitives |
| `render.textures` | string[] | Shared texture files the GLB references |
| `render.embedded_textures` | int | Images inside the GLB (characters and animsets as shipped) |
| `render.lods` | object[] | `{node, triangles, vertices, error_m}` (`vertices` since 9: POSITION count submitted per level), LOD0 first. **Empty ⇔ the asset is not curated yet**: LODs (and meshopt, KTX2) are built only for assets a consumer pulled into the curation manifest, incrementally; the raw entries stay `processed: false` with no LODs (Loïc, 2026-11-06) |
| `bounds.render` | AABB | LOD0 mesh bounds in the asset frame. Skinned meshes: bind pose |
| `forward` | string | Optional. The local axis the asset faces when it is not `+Z` (§2). Absent in revision 1 |

### 5.2 `character` and `animset`

| Field | Kinds | Content |
|---|---|---|
| `rig.name` | both | `medium` or `large`: KayKit's `Rig_Medium` / `Rig_Large`. Matched by rest pose, not by name (both rigs have the same 23 joint names). `null` if no rig matches |
| `rig.joints` | both | Joint names in this GLB's skin order. **Bind clips by joint name, never by index**: the order differs between files |
| `rig.rest_differs` | both | Joints whose rest translation differs from the rig's animation files. Today `["head"]` on 9 Rig_Large characters (0.115 m higher) |
| `parts` | character | Mesh node names (KayKit characters are modular: arms, legs, body, head, accessories) |
| `clips` | animset | `[{name, duration_s, channels}]`. Clips play in place unless stated later |

An `animset` GLB as shipped also holds KayKit's mannequin mesh; draw nothing from it, take only its animations.

Revision 1 does not yet publish the fields of the brief's §3 that need curation: `footprint`, `colliders` (with
`role`), `pick`, `variants`, `scatter`, `grid`/`connectors`, `sockets`, clip categories and events. Each arrives with
its own revision.

### 5.3 Impostor (revision 5, curated trees)

The far level of a curated tree: a camera-facing quad textured with pre-rendered views
(`doc/design/ASSET/05-impostors.md`). It is the **last entry of `render.lods`**: `{node: null, kind: "impostor",
triangles: 2, error_m}`, switched by the same pixel rule as the mesh levels.

```json
"impostor": { "albedo": "<id>.imp_albedo-<rev>.ktx2", "normal": "<model>.imp_normal-<rev>.ktx2",
              "grid": [8, 3], "view_px": 64, "yaws": 8, "elevations_deg": [0, 40], "top": true,
              "center": [x, y, z], "radius": r }
```

- **Atlases**, KTX2 UASTC with full mip chains: `albedo` (sRGB albedo, alpha = coverage) and `normal` (linear,
  camera-space normal of each view: rgb = xyz × 0.5 + 0.5, x right, y up, z towards the camera; alpha = coverage). The
  normal atlas is per model (shared by its colour variants, same geometry), the albedo per asset. Both are entries of
  the catalogue's `textures` table; the catalogue asset entry names them (`impostor: {albedo, normal}`).
- **Grid**: `grid[0]` columns × `grid[1]` rows of `view_px` square views, the image's top row first. Row r < elevations
  = elevation `elevations_deg[r]`, column c = yaw c × 360 / `yaws`; the top view (when `top`) at the last row, column
  0. Yaw is the direction the asset is seen FROM, in the asset frame: yaw 0 = from +Z (its front), increasing towards
  +X; elevation upwards. Each view is an orthographic render of side 2 × `radius`, centred on `center` (asset frame).
- **Alpha** mips preserve each view's coverage at level 0 (share of texels with alpha ≥ 0.5): alpha-test at 0.5.
- **Shadows**: impostors cast none (reference shader); the switch distance is where shadows of trees end.
- The TS reader's `createImpostor(scene, catalogue, descriptor)` builds the quad mesh and the reference shader (view
  pick, yaw blend, relighting from the scene's directional + hemispheric light, dithered fade-in); thin instances work.

### 5.4 Dungeon tiles (revision 6): `tile`, `mount`, `light`

Dungeon Pack pieces stay `kind: prop`; grid pieces carry a `tile` block (`doc/design/ASSET/06-tiles.md`, agreed with
DUNGN). The catalogue entry summarises it: `tile: {slot, covers?, opening?}`.

**Rotation convention.** A grid piece is placed with q quarter turns, q ∈ {0, 1, 2, 3}: a yaw of q × 90° about +Y in
the glTF right-handed frame. One quarter turn maps +Z → +X and +X → −Z. Every half-edge list (`covers`) and every
`side` rotates with it. Test vector (asserted by the pipeline's tests): `wall_corner` covers `[-x, +z]` at q = 0,
`[+z, +x]` at q = 1, `[+x, -z]` at q = 2, `[-z, -x]` at q = 3. **Every quarter turn is allowed for every grid piece**;
`symmetry` only says which turns give identical results (to skip duplicate candidates).

| `tile` field | Content |
|---|---|
| `grid` | `{cell_m, level_m}`: 4 / 4 for the pack (`wall_corner_small`: 2 m sub-grid) |
| `slot` | `cell` · `edge` · `vertex` · `multi` · `wall_mount` · `free` |
| `footprint` | `[w, d, levels]` in cells, on `cell` / `multi` pieces. 0.5 = half a cell (2 m floors go four to a cell). Stairs `[1, 1, 2]` / `[1, 2, 2]` |
| `anchor` | `{at, offset_m}`: `at` ∈ `cell_center` · `edge_mid` · `vertex`; the asset origin is at the slot's anchor point + `offset_m` (asset frame, rotation 0). Stairs: their origin is on the top edge, `offset_m` [0, 0, −2] (or −4 for 8 m stairs). `ceiling_tile`: [0, 4, 0], at the cell's top (`level_m`) |
| `covers` | `edge` / `vertex` / `wall_mount` pieces: half-edges at rotation 0 relative to the anchor, among `-x +x -z +z`, edge pieces lying along local X. Measured from the mesh (floor plan rasterised at 0.25 m). For vertex pieces it is the incident mask. Published, measured: `wall` [-x,+x] · `wall_half` [+x] · `wall_half_endcap` [-x] · `wall_corner` [-x,+z] · `wall_tsplit` [-x,+x,+z] · `wall_crossing` [-x,+x,-z,+z] · `wall_doorway` [-x,+x] · `wall_gated` [-x,+x] · `wall_pillar` [-x,+x] · `pillar` [] |
| `opening` | `door` · `gate` · `window` · `arch` on full-edge-only pieces: the edge's connector type |
| `connectors` | `[{side, index, level, type}]`: stairs today: `stair_bottom` on the low side (level 0), `stair_top` on the high side (top level). Type ∈ `wall` `door` `gate` `window` `arch` `open` `stair_top` `stair_bottom` |
| `symmetry` | `none` · `half` · `quarter`: duplicate-candidate hint only (above) |
| `faces` | `both` · `+z`: one-sided pieces, room side = local +Z |
| `joint_overlap_m` | 0.5: overlap with a perpendicular wall at a vertex, exempt from AABB overlap checks |
| `side_overlap_m` | Stairs wider than the cell: how far they reach into each side wall (`stairs`, `stairs_long` 0.5 m; `stairs_wide` 1.5 m). `stairs_narrow` and `stairs_modular_*` are 4 m: prefer them |
| `walk` | `{kind: flat, height_m}` · `{kind: ramp, axis, from_m, to_m}` (`axis` points up the stairs) · `{kind: blocked}` · `{kind: none}`: walk surface until colliders with roles exist |

| Field (any piece) | Content |
|---|---|
| `mount` | `{anchor, height_m, depth_m}`. `anchor` `wall_face` (origin on the wall's room face) · `edge_mid` (origin on the wall's centre line) · `vertex`; local +Z points into the room; `height_m` = suggested height of the origin above the floor; `depth_m` informative (max local z) |
| `light` | `{pos, radius_m, color, estimated}`: emitter in the asset frame; `estimated: true` when taken as the top centre of the bounds, not from an emissive part |

Tags (§7): `use:` structure · floor · wall · joint · stair · ceiling · dressing_wall · dressing_floor · dressing_table ·
clutter · loot · light; `theme:` keep · mine · quarters; `class:` floor_stone · floor_wood · floor_dirt · floor_grate ·
floor_trap · foundation · ceiling · wall_plain · wall_deco · wall_broken · wall_pillar · door · gate · window · arch ·
stairs · stairs_side · stairs_wood · pillar · barrier · scaffold · banner · torch · shelf · candle · furniture ·
tableware · storage · loot · mine · debris · key; `family:` + `state:` (plain · decorated · broken · tablecloth).

## 6. GLB

- glTF 2.0 binary, one scene, the frame of §2.
- **Revision 1 (`processed: false`)**: geometry, materials and animations exactly as KayKit ships them; no meshopt, no
  quantization, no LODs.
  - Props: the source `.gltf` + `.bin` packed into one GLB; its image moved out to the shared pack texture, referenced
    by relative URI (same folder): load the GLB from its URL and the texture resolves.
  - Characters and animsets: the source `.glb` byte for byte (texture embedded).
- **Curated (`processed: true`, revision 4)**: today the `use:scatter` trees, rocks and bushes.
  - **Required extensions** `EXT_meshopt_compression` and `KHR_mesh_quantization` (gltfpack 1.3, meshoptimizer). A reader
    needs Babylon's meshopt decoder: `asset serve` serves the pinned copy at `/_decoders/babylon-<version>/`
    (`decoders.lock.json`), and the TS reader's `loadAssetContainer` configures it on the first load. Never a CDN.
  - **LOD nodes**: the scene's roots are sibling nodes `lod0`, `lod1`, … named in `render.lods` (LOD0 first, with
    `triangles` and `error_m`). Levels after `lod0` carry `KHR_node_visibility {visible: false}` (listed in
    `extensionsUsed`, never required): a reader that ignores LODs draws LOD0 only. Babylon 9.26.2 implements the
    extension (loaders `KHR_node_visibility.pure.js`). The TS reader's `applyLods(root, descriptor)` wires the switch
    (Babylon `addLODLevel`, distance = `error_m × pixels-per-metre-at-1-m / threshold px`); consumers never touch node
    visibility.
  - Each level is the source mesh simplified to an error bound (strict: UV seams kept, so palette colours never
    shift); one material and one shared texture for all levels. Textures stay PNG until the KTX2 step (D14).
- Announced in the changelog before publishing.

## 7. Tags

Tags are the query API: a consumer asks "every `kind:prop` with `pack:forest` and `variant:color1`", never a file
name. Format `namespace:value`, lowercase snake_case values. Unknown namespaces are ignored (rule 2); an unknown value
in a known namespace is a value you have no use for, not an error.

| Namespace | Revision | Values | Meaning |
|---|---|---|---|
| `kind` | 1 | as `kind` | Duplicate of the field, for tag-only queries |
| `pack` | 1 | §9 | KayKit pack |
| `group` | 1 | folder path in the pack, dot-separated (`buildings`, `decoration.nature`, `tiles.rivers`) | Where KayKit filed it |
| `variant` | 1 | `color1`…`color8`, `blue`, `green`, `red`, `yellow`, `neutral`, `waterless` | Colour (or no-water) sibling of the same model |
| `size` | 1 | `large` | KayKit's `_Large` model |
| `drop` | 1 | Mystery Monthly drop (`orc_raider`, `black_knight`, …) | Which monthly set |
| `rig` | 1 | `medium`, `large` | Characters and animsets |
| `class` | 3 (8: `building`, `ruin`, `town_wall`, `fence`, `clutter`) | `tree`, `bush`, `rock`, `grass`, `flower`, `mushroom`, `log`, `tree_cluster`, `landform`, `building`, `ruin`, `town_wall`, `fence`, `clutter` | Curated: what it is. One per asset. Today on Forest, Hex nature and Resource |
| `shape` | 3 | `broadleaf_round`, `broadleaf_box`, `umbrella`, `conifer_stacked`, `pine`, `bare` | Curated, trees: the silhouette, so a forest can be mixed by shape |
| `biome` | 3 | `temperate`, `boreal`, `arid`, `alpine`, `swamp` | Curated: biomes the asset fits, **by shape only** (zero or more). Colour is the consumer's choice through `variant:colorN` |
| `use` | 3 | `scatter`, `dressing`, `building`, `terrain` | Curated: purpose. `scatter` props carry `scatter` hints; `terrain` = landform kits kept out of scatter (Forest hill kit, Hex hills/mountains); Hex tree clusters are `dressing` |
| `kit` | 7 (8: `street`, `camp`) | `lair`, `ruin`, `street`, `camp` | Groups pieces for TERRA's recipes (lairs, ruins, town streets, camps); a piece keeps its own `use`/`class` |
| `building` | 8 | `home` `tavern` `blacksmith` `market` `townhall` `church` `shrine` `barracks` `archery` `stables` `workshop` `mill` `mine` `farm` `well` `tower` `castle` `docks` `bridge` `stage` `tent` `scaffolding` | `class:building` (Hex, D20): what the building is |
| `grass_density` | 7 | `field` (≤ 44 triangles), `clump` | `class:grass`: tufts for dense fields vs hero clumps |
| `theme` | 6 | `keep`, `mine`, `quarters` | Dungeon theme (§5.4) |
| `family`, `state` | 6 | base name; `plain` · `decorated` · `broken` · `tablecloth` | Sibling grouping for variety swaps (§5.4) |

## 8. Identity

- **Asset id** `kk.<pack>.<name>[.<variant>]`: lowercase, stable forever. `<name>` is the KayKit file name in snake_case
  with the variant token removed (`Bush_1_A_Color1.gltf` in `Color1/` → `kk.forest.bush_1_a.color1`). Assets built
  later by script: `mm.<area>.<name>`.
- **Texture id** `kk.<pack>.<image file name>`; identical images in one pack are one texture.
- One content, one asset: a file KayKit ships in several places with identical bytes is published once (the animation
  GLBs, copied into six packs, are `kk.anim.*`).
- **Announcing:** each new catalogue version is reported to `mmo-main` with what changed (new ids, bumped revisions).

## 9. Packs

`adv` Adventurers 2.0 · `anim` Character Animations 1.1 · `block` Block Bits · `boardgame` Board Game Bits · `city`
City Builder Bits · `dungeon` Dungeon Pack 1.1 · `weapons` Fantasy Weapons Bits · `forest` Forest Nature Pack ·
`furniture` Furniture Bits · `halloween` · `holiday` · `hex` Medieval Hexagon Pack · `mixed1` / `mixed2` Mixed Bag ·
`mm4` / `mm5` / `mm6` Mystery Monthly Series 4-6 · `platformer` · `proto` Prototype Bits · `rpgtools` RPG Tools Bits ·
`resource` Resource Bits · `restaurant` · `skeletons` Skeletons 1.1 · `space` Space Base Bits.

---

## Changelog

Newest first. *Additive*: readers may ignore it. *Semantic*: a value's meaning or a rule changed, same fields.
*Breaking*: `schema` changes. Each entry names the first catalogue carrying it and what a reader has to do.

### Revision 10: 2026-11-06 (additive + fix)
- `source.bound_textures` (descriptor): PNGs the import bound to an untextured material named exactly like them
  (KayKit shipped `OrcRaider.glb` without its texture; its material `orc_texture_A` matches the drop's
  `textures/orc_texture_A.png`). `kk.mm4.orcraider` at a new revision now references the published texture (it
  rendered flat white).
- The publish fails when a material samples a texture that does not resolve, or a character material samples none
  and has no explicit colour.
- **Reader note (RENDR):** a material with `metallicFactor` 1 renders near-black without an environment texture
  (IBL / reflection probe). Among the characters only `paladin_metallic` (Paladin, Paladin with helmet) is metallic;
  Black Knight and the robots are `metallicFactor` 0, so a dark render there has another cause. Merged crowd LODs carry
  metallic as a `COLOR_0` flag (08-characters.md §1.1), so the environment texture is needed there too.

### Revision 9: 2026-11-06 (additive)
- `render.lods[].vertices` on every level, impostor included (4) (D23: on weaker GPUs vertex throughput binds before
  fill rate; thresholds are tuned per target class with vertices and triangles). 1 035 assets at a new revision
  (descriptors only; GLBs unchanged).

### Revision 8: 2026-11-06 (additive)
- **Hex buildings as exterior town dressing (D20)**: 115 `class:building` + `use:building` + `building:<type>`
  (§7), curated with LODs like scatter props (E 0.02 / 0.05, `processed: true`); no interiors. Hex walls
  (`class:town_wall`), fences (`class:fence`), 51 clutter pieces (`class:clutter`, `kit:street`; tents, racks,
  targets, buckets also `kit:camp`); `building_destroyed` → `class:ruin`, `kit:ruin`.
- Reader: to dress towns, query `class:building` / `building:*` and `kit:street`; buildings need the meshopt decoder
  like every curated GLB.
- **Batching invariant (D21)**, checked at publish: every curated GLB has exactly one material, and all curated GLBs
  of a pack name the same texture (one atlas per pack), so thin instances per (asset, LOD level) are one draw each.
  The four Forest `grass_N[_singlesided]_mesh` (untextured helper geometry, no material) lose their curated tags
  (new revision).

### Revision 7: 2026-11-06 (additive + semantic)
- Tags `kit:ruin` / `kit:lair` (Forest rocks and bare trees, Dungeon broken walls, pillars, columns, rubble, dirt floors,
  chests, coins, rocks) and `grass_density:field|clump` (§7). 745 assets at a new revision (GLBs unchanged).
- **Curation is RPG / medieval only (D19).** City Builder, Furniture and Space Base are excluded packs (never curated,
  raw index only). The Resource pack keeps its curated tags only on medieval items (wood, stone, food, textiles, ores
  and bars, wooden crates, coins): 35 modern items (plastic and wooden pallets, money bills, fuel barrels and jerrycans,
  cardboard boxes, machine parts) lose `use:dressing` (new revision).
- Reader: to build lairs / ruins, query `kit:`; for dense grass, `grass_density:field`. A reader that took every
  Resource item as dressing gets fewer.

### Revision 6: 2026-11-06 (additive)
- Dungeon tiles (§5.4): `tile` block on the 108 grid pieces of the Dungeon Pack, `mount` on wall-mounted pieces,
  `light` on lit pieces, catalogue summary `tile: {slot, covers, opening}`, tags `use:` / `theme:` / `class:` /
  `family:` / `state:` on all 283 pieces (new revisions; GLBs unchanged). Rotation convention and its test vector.
- Reader: to assemble dungeons, read `tile` (C# `AssetCatalogue` exposes it). Otherwise nothing.

### Revision 5: 2026-11-06 (additive)
- Impostors on the 208 curated trees (§5.3): descriptor `impostor`, a last `render.lods` entry of kind `impostor`,
  catalogue asset entry `impostor: {albedo, normal}`, and the atlases in the catalogue `textures` table (208 albedo, 32
  normal). Trees at a new revision (their GLBs unchanged).
- Reader: to draw trees beyond their last mesh level, `createImpostor` (or your own shader following §5.3). A reader that
  ignores it keeps drawing the last mesh level; a reader that iterates `render.lods` must skip the entry with
  `node: null`.

### Revision 4: 2026-11-06, catalogue `9` (catalogue `8` had the same data under format_revision 3; additive for readers that draw LOD0; new required extensions on curated GLBs)
- The 920 `use:scatter` trees (208), rocks (536) and bushes (176) are curated: `processed: true`, meshopt + quantized
  GLBs with LOD nodes and `render.lods` filled (§5.1, §6), from `curation/props.json` `lod_defaults` (tree E 0.02 /
  0.05, rock 0.05 / 0.1, bush 0.05; `doc/design/ASSET/04-lods.md`). New revision for each; catalogue `triangles` stays
  LOD0, `bytes` is the packed GLB with all its levels (medians: tree 23.1 → 17.5 KB, bush 6.0 → 5.7 KB, rock 8.1 → 9.9 KB:
  two LOD levels cost more than compression saves on a 168-triangle rock).
- Decoders served by `asset serve` under `/_decoders/` (§6).
- Reader: a Babylon reader must have the meshopt decoder configured (`loadAssetContainer` does it); call
  `applyLods(root, descriptor)` to switch levels by distance. A reader that does neither and loads a curated GLB
  without a meshopt decoder fails to load it.

### Revision 3: 2026-11-06, catalogue `7` (additive; catalogue `6` had the same data under format_revision 2)
- Curated tags `class`, `shape`, `biome`, `use` (§7) on Forest (1 584), Hex nature and Resource props, from
  `curation/props.json` (`doc/design/ASSET/03-prop-curation.md`): 1 707 assets, descriptors at a new revision (GLB bytes
  unchanged).
- Catalogue entries: `scale` (when not 1), `footprint_m` (every prop), `scatter` (`use:scatter`: 1 052 assets) (§4.2).
- `render.lods` empty ⇔ not curated (§5.1): a rule, no data change.
- Reader: to place props by class/biome/shape, query the tags and read `footprint_m` / `scatter`. Otherwise nothing.

### Revision 2: 2026-11-06, catalogue `5` (semantic + additive)
- World scale (§2, D15): the 476 `city` and `hex` assets are now at world scale, ×5.3 and ×8.9 (revision 4 of each;
  revisions 2 and 3 were intermediate factors, never announced). The GLB holds the source scene under a root node
  `kk_world_scale`; catalogue and descriptor `bounds` and `triangles` are measured at world scale.
- `source.scale` (additive, §5.1) on those assets.
- Every other asset is unchanged (same revision, same bytes).
- Reader: nothing to do if you used the data verbatim. If you rescaled `city` or `hex` by hand, remove it.

### Revision 1: 2026-11-06, catalogue `1` (baseline)
- v0 catalogue over the raw KayKit collection: 4 519 assets (4 441 `prop`, 64 `character`, 14 `animset`), 147 shared
  textures, all `processed: false`, all at revision 1.
- Reader: everything above.
