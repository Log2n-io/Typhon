# Asset format

The contract between the ASSET pipeline (`scripts/asset.py`) and everything that reads its published set: the TS reader
(`reader-ts/`), the C# reader (later), and through them TERRA, DUNGN, AVATR, RENDR, SHARD, MOTOR.

**Format revision 63** (2026-11-08). Every change to what is published gets a revision and an entry in the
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
  "format_revision": 44,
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
- `variant_of`, `variant_uv_offset` (revision 24, curated colour variants): the variant is its base asset (`color1`,
  else `neutral`) but for the base colour texture's UV offset: same GLB binary byte for byte, same JSON up to float
  printing, only `KHR_texture_transform.offset` moved by `[du, dv]` on every material; or, for raw GLBs whose UVs are
  baked per colour (grass, flowers), every buffer equal but TEXCOORD_0, shifted by `[du, dv]` on every vertex
  (verified at publish). Draw all
  variants of a model as ONE instanced mesh of the base: per instance, `uv = base transform(uv) + [du, dv]`. Absent
  on a family that does not collapse (Hex buildings: only the team-colour vertices shift).
- `impostor_arrays` (revision 30): for every colour family collapsed onto its base (`variant_of`) whose members all
  have an impostor of one atlas size, `{<base id>: {width, height, albedo: [file], normal}}`: the members' albedo atlases
  as the layers of ONE texture array (layer order = list order: the base, then the variants by id) and their shared
  normal atlas. Members' entries carry `impostor_array` (the base id) and `impostor_layer`. No new files: draw all
  variants' impostors as one instanced quad with a per-instance layer (TS reader `loadImpostorArray`).
- `texture_arrays` (revision 21): the character texture arrays (A4d, D14). `{char512: {size: 512, layers: [file]},
  char1024: {size: 1024, layers: [file]}}`: each layer is its own KTX2 UASTC + zstd file (sRGB, full mips) at the
  array's size, `<texture id>.uastc<size>-<rev>.ktx2` (also in `textures`): the texture a curated character's
  merged levels sample (the `.merged` atlas where painted), in the smallest class whose level 0 stays within 4/255
  of the original at its users' UVs (measured at publish, build fails over). Layer order = the list order. Every
  layer file loads alone through a standard KTX2 loader; a consumer builds the GPU 2D array by transcoding each layer
  (the TS reader's `loadCharacterArrays` does it). `max_mip` (revision 27): the last mip level whose smallest swatch
  cell is still >= 4 texels wide; clamp the sampler's max LOD to it (the mips are whole-image, so lower levels blend
  neighbouring palette swatches). Curated characters' entries carry `texture_array: {array, layer}`.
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
| `source` | object | `{collection, file, duplicates[], license, scale?}`: provenance only (rule 7). `duplicates`: other paths of the collection with identical content, folded into this asset. `scale` (revision 2): the curated world-scale factor baked into the GLB (§2); absent = 1. Derived assets (revision 32) add `derived_from` (the KayKit id) and `derive` (`{scale?, uv_remap?: {rect, offset} or a list (33), sink?, merge? (33): [{id, source, pos, yaw, scale}]}`), provenance only: everything is baked |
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
| `part_slots` | character (curated, revision 20) | `[{node, slot, replaces?, requires?}]`, one entry per part node (the nodes of `parts`); several nodes may share a slot. `slot` ∈ `body` · `head` · `arm.l` · `arm.r` · `leg.l` · `leg.r` · `headwear` · `face` · `neck` · `back` · `shoulder.l` · `shoulder.r` · `waist` · `tail` · `extra`. `head` holds the anatomy that swaps with it (skeleton eyes and jaw, a skull); `extra` = no rule matched (listed in the build report). `replaces`: slots this node stands in for (headwear on a character with no head node: `[head]`). `requires`: slots that must be present (a helmet visor requires `headwear`). Assigned by node-name suffix (`curation/characters.json` `slot_rules`) |
| `sockets` | character (curated, revision 20) | `{name: {joint, pos, rot, socket_verified}}`: an attachment frame as an offset from a rig joint in its bind frame (`pos` metres, `rot` quaternion `[x, y, z, w]`). `hand.r` / `hand.l` (the hand slot joints, identity: `weapon.grip` is relative to them), `back` (on `chest`, on the outermost back surface: a cape or backpack pushes it out; faces −Z), `hip.r` / `hip.l` (on `hips`, side surfaces, +X = the character's left), `overhead` (on `head`, 0.25 m above the head top), revision 39: `head_top` (on `head`, at the top of the head part, headwear excluded: where a hat swap sits), `chest` (on `chest`, at the body's front surface: spell origin, hit FX), `feet` (on `hips`, on the ground below: ground FX). Measured per character on its bind-pose mesh; the build checks that `chest`, `hips` and `head` are unrotated at bind (1e-4), so the offsets are in glTF world axes. `socket_verified`: AVATR's visual check |
| `regions` | character (curated, revision 14) | `{atlas, grid_px, cells: [{rect, region, painted?, base_lum, top, bottom}]}`: the colour cells of the atlas the merged levels sample (same UV space as lod0's texture), each labelled `skin` · `hair` · `shirt` · `pants` · `accent` · `metal` · `fixed`. `rect` `[u0, v0, u1, v1]` (v down, as glTF UVs), covering a whole swatch cell (thin highlight strips inside it share its region). `grid_px`: the swatch cell size in pixels (`[128, 256]` on most 1024² atlases), `null` when the atlas has no grid. `painted`: a reserved cell holding an untextured material's colour (merged levels), always `fixed`. Every cell the character's UVs sample is listed; a recolour (region remap) changes listed regions and leaves `fixed` untouched. Revision 15, measured on `atlas`: `base_lum` = mean **linear** Rec. 709 luminance over the whole cell (strips included), `top` / `bottom` = linear RGB of its first / last pixel row over the central half of the cell (the gradient's ends): a remap needs no atlas fetch |
| `clips` | animset | `[{name, duration_s, channels, loop?, contacts?, locomotion?, natural_speed_mps?, direction?, speed_source?, speed_note?}]`. Clips play in place. Revision 26 (AVATR's measurements on each rig's mannequin, `curation/clips.json`): `loop`; `contacts` `{l, r}`: per foot, the phase intervals `[[start, end]]` (0..1 of the cycle) the foot is planted; `locomotion: true` on looping travel clips (walk, run, crawl, crouch, sneak, strafe), which alone carry `natural_speed_mps` (in-place travel speed of the rig at its mannequin size, m/s), `direction` `[x, z]` (unit, x = the character's left, z = forward: strafes travel at 60°, not 90°) and `speed_source`: `contacts` (measured from planted feet) or `stride` (flight-phase runs with no measurable contact: estimated from the feet's fore-aft excursion, calibrated on Medium Running_A; Large Running_A ±~13 %). A locomotion clip without a known speed has none (never 0) and a `speed_note`. **Revision 37** (AVATR A4, every clip): `category` ∈ locomotion · combat_melee · combat_ranged · magic · react · death · idle · emote · tool · sit_lie · special · pose, with `category_source` (`rule`: from the clip name; `avatr`: AVATR's value); `upper_ok` (playable on the upper body while the legs run the locomotion blend space) with `upper_ok_source`; `events` `[{type, phase, source, foot?, joint?}]` sorted by `phase` (0..1 of the clip, rate independent): `footstep` (each contact start, `source: contacts`, `foot`), `hit` (melee strikes: the peak speed of the striking end, `joint` handslot.r / foot.r for kicks / the faster hand for dual wield, `source: peak_speed`), `release` (shots, spells, throws, bow releases: peak speed of the casting hand, `peak_speed`), `cancel` (the combo window opens: halfway between the hit and the end, `source: rule`, a guess). AVATR overrides any of the three per clip in `curation/clips.json` (`source: avatr`). **Revision 39** (AVATR A4 item 2): `excluded` (never played: `T-Pose`, `EXPERIMENTAL_*` transforms), `additive_ok` (usable as an additive layer: the `react` clips), `displacement` (non-looping clips whose hips travel ≥ 0.2 m horizontally: `[[phase, dx, dz]]`, 9 samples from the first frame, x = the character's left, z = forward; clips play in place, so this is the motion the game applies, measured on the rig's mannequin). AVATR overrides these per clip too |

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
| `opening_part` | Revision 38 (DUNGN door layer), on opening pieces with a moving part, its own GLB node: `{node, motion: swing, hinge: [x, y, z], axis: [0, 1, 0], open_deg: [-90, 90]}` (door leaves: KayKit pivots the leaf at its hinge, so `hinge` is the leaf node's origin, measured: `wall_doorway(_scaffold)` x −0.82) or `{node, motion: lift, travel_m}` (`wall_gated`: the portcullis bars split off the piece's single mesh into `wall_gated_portcullis` by mesh islands inside the opening; travel = the opening height, 2.94 m). The piece's `door` collider (§5.6) is the part's closed volume: open = remove it (or move it with the part). Opening pieces WITHOUT a moving part (`wall_doorway_sides`, `wall_doorway_tsplit`, arches) are free passages: no `door` collider |
| `walk` | `{kind: flat, height_m}` · `{kind: ramp, axis, from_m, to_m}` (`axis` points up the stairs) · `{kind: blocked}` · `{kind: none}`: walk surface until colliders with roles exist |

| Field (any piece) | Content |
|---|---|
| `mount` | `{anchor, height_m, depth_m}`. `anchor` `wall_face` (origin on the wall's room face) · `edge_mid` (origin on the wall's centre line) · `vertex`; local +Z points into the room; `height_m` = suggested height of the origin above the floor; `depth_m` informative (max local z) |
| `light` | `{pos, radius_m, color, estimated, emissive?}`: emitter in the asset frame; `estimated: true` when taken as the top centre of the bounds, not from an emissive part. Revision 56: `emissive: "flags"` = the flame's vertices carry `_FLAGS` (§6 layout) R = 1, every other vertex R = 0 (one mesh, one material: D21); shade R emissive (the vertex's albedo glows; the TS reader's `FlagsMaterialPlugin` does it); `pos` is then the centre of the flame vertices (several flames: all of them), `estimated: false` |

Tags (§7): `use:` structure · floor · wall · joint · stair · ceiling · dressing_wall · dressing_floor · dressing_table ·
clutter · loot · light; `theme:` keep · mine · quarters; `class:` floor_stone · floor_wood · floor_dirt · floor_grate ·
floor_trap · foundation · ceiling · wall_plain · wall_deco · wall_broken · wall_pillar · door · gate · window · arch ·
stairs · stairs_side · stairs_wood · pillar · barrier · scaffold · banner · torch · shelf · candle · furniture ·
tableware · storage · loot · mine · debris · key; `family:` + `state:` (plain · decorated · broken · tablecloth).

### 5.5 Held props (revision 17): `weapon`

Weapons, shields, tools, thrown items stay `kind: prop` with a `weapon` block (08-characters.md §5); the catalogue
entry carries `weapon: {hand, family}`.

| Field | Content |
|---|---|
| `hand` | `main` · `off` · `both` |
| `family` | `1h` · `2h` · `dual` · `bow` · `crossbow` · `rifle` · `pistol` · `shotgun` · `heavy` · `thrown` · `staff` · `wand` · `shield` · `unarmed` · `tool` |
| `grip` | `{pos, rot}`: the prop's transform relative to the character's hand slot (`handslot.r` for `main`/`both`, `handslot.l` for `off`), glTF frame. **Identity** today: KayKit authors held props around the hand slot |
| `grip_verified` | `false` until AVATR M1 checks the grip on a rig and corrects it per prop |
| `for_rig` | `medium` · `large` (`*_large` props) |
| `hand_scale_by_rig` | Revision 23: `{rig: scale}` for the rigs the prop is NOT authored for: Medium props in Large hands take 2.41 (the measured wrist-to-hand-slot length ratio, identical on all 7 Large / 32 Medium characters; the build checks it). Multiplies `hand_scale`, only while held. A curated `<id>_large` variant, when one exists, will be named instead (`variants.large`; none today) |
| `sheath_rot` | Revision 29, hip-sheathed props: the prop's rotation relative to its hip socket (whose own `rot` is [1, 0, 0, 0], blade down): the prop's long axis turned down and BACKWARDS at the smallest tilt from vertical (15°..80°) whose tip stays below the hip and 5 cm above the ground on every rig at its in-hand scale; a prop no tilt clears gets `sheath: back` |
| `sheath` | Revision 20: the socket the prop rests in when not held: `back` for two-handed, long (rifle, shotgun, heavy, staff, bow) and shields; `hip.r` for main-hand, `hip.l` for off-hand otherwise |
| `hand_scale` | Optional (revision 19), absent = 1: uniform scale a reader applies to the prop **only while held**, about the hand slot. World placement keeps the published size. Today the 8 platformer bombs, 0.35 (head-sized at world scale) |

A held prop samples its owner character's atlas (a layer of the character texture arrays), so D21 groups kit props by
texture, not by pack. A prop with several materials (ballistic shields: texture + transparent visor) keeps them at
lod0 and is merged at lod1/lod2 like a character: one material, painted cell (in the first free 16 px cell from the
texture's bottom-right, shared by every merged user of that texture), `_FLAGS`.

### 5.6 Colliders and pick shapes (revision 29): `colliders`, `pick`, `blocking`

Curated props carry measured collision data (A2, agreed with mmo-main); gates and the derived bridges since revision
34; dungeon grid pieces since 35; Hex buildings since 36 (every curated asset with a body now has colliders, except the
two skewed KayKit bridges: use their `_road` copies).

**Walk contract (revision 35, for MOTOR and DUNGN).** Walkable surfaces are `floor` colliders: flat `box`es (their top
face) and `ramp`s (a linear surface). Consecutive walk surfaces of one asset meet within **0.2 m** vertically (exception, revision 40: a door or gate
sill, ≤ 0.4 m) (ramp to
ramp: exactly, they share their end points; ramp to box: at most 0.2 m), so a mover with a step-up of at least 0.25 m
walks them (an assumption until MOTOR defines its own). Stairs are ramps through the step **nosings** (the front edge
of each tread): a mover on a stair ramp stands up to one riser above the tread behind it, and a stair ramp starts up
to one riser **before** the piece (where the nosing line meets the floor). `wall` / `obstacle` / `door` boxes never
reach above a walk surface they lie under (stair bodies are capped 0.3 m under their ramp).

**Structure pieces (revision 35: dungeon grid pieces).** Measured on a 0.25 m floor-plan raster: each column's solid
intervals from a vertical ray (an up-facing face starts solid, a down-facing face ends it; KayKit meshes have open
bottoms, so solid continues to the piece's lowest point), merged into boxes. A solid whose top is within 0.3 m of
level 0 is `floor`; others are `wall`, with true vertical extent: a lintel or cornice starts at its underside (≥ 2 m:
the space under it is free); a wall starting lower than 2 m reaches the floor (nothing lower than a passage is
passable: the wall under a window sill). Pieces whose `walk` is `none` (dressing) carry no colliders yet; ceilings
(revision 58) carry one `wall` box over the slab's whole footprint, a broken ceiling's hole included.
`joint_overlap_m` stands: wall colliders reach the same 0.5 m into the vertex as the mesh.

**Limits (revision 37, code review).** A rise steeper than 45° in a measured walk profile is a `wall` riser, never a
`floor` ramp. A stair's profile ends before the first jump taller than 1.5 × its riser (and 0.75 m): a wall or post at
the top end never becomes the landing. Curated props of every class carry colliders or an explicit
`blocking: false` (banners, tableware, candles, keys: walk-through; mine tools, torches, debris: walk-through under
0.5 m, else a box); the build fails on a curated class without a rule.

**Buildings (revision 36: Hex `class:building`).** Exterior shells: the same column solids on a 1 m raster, wall tops
merged within 2 m, and solids starting above 4.5 m dropped (roofs, upper storeys: no body reaches them; the `pick`
box covers selection). ±0.5 m on the footprint, 9–120 boxes per building. **No door gaps:** the Hex buildings have
no interiors (D20), so an opening would lead into the mesh's empty inside; doors are solid until a building carries
`portals` (interaction points) or an interior kit replaces it. **Assumption (not a contract yet):** dropping solids
above 4.5 m is valid for bodies only; line of sight and projectiles (D9 tab-target) will need the full shape: they use
the `pick` box or a full shell, to be decided with COMBT. **Known limit:** a single-sided overhang (an eave with no
underside) reads as solid down to the ground, so a building's colliders may cover the ground under its eaves
(conservative: it blocks, it never lets a body through a wall).

| Field | Content |
|---|---|
| `colliders` | `[{role, shape, center, size?, radius?, height?}]`, asset frame, metres. `role` ∈ `obstacle` (blocks movement, not walkable) · `wall` · `floor` (walkable) · `door` (revision 35: a door leaf or portcullis filling an opening, the consumer decides open or closed); `shape` ∈ `box` (`size` [x, y, z], axis-aligned) · `cylinder` (`radius`, `height`, axis +Y) · `ramp` (revision 35, role `floor` only: `{from: [x, y, z], to: [x, y, z], width}`, no `center`: the walk surface's centre line runs straight from `from` to `to` (any direction, any slope), `width` across, horizontal and perpendicular to it; a surface, no thickness). The role `ramp` of revision 29 was never published and is withdrawn. Every shape at its TRUE vertical extent: no blocking band in the data, the consumer decides what blocks a body of its height (2.2 m chibis, ~4 m Large rig). Trees: one trunk cylinder from the lowest vertex to the first branching (canopies never collide); upright stumps a cylinder; rocks, bushes ≥ 0.5 m, logs, clutter, ammo, emplacements: an obstacle box |
| `pick` | `[{shape, center, size}]`: the tight visual volume for selection and raycasts, never for movement |
| `blocking` | `true` when `colliders` is non-empty; `false` for walk-through props (flowers, grass, mushrooms and bushes under 0.5 m, water plants, held weapons, effects), explicit so absence is never ambiguous. Also in the catalogue entry |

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
- **Curated characters (revision 11)**: the medieval-fantasy characters of `curation/characters.json`
  (`doc/design/ASSET/08-characters.md` §1). meshopt + quantization (positions stay float: inverse bind matrices are
  bit-exact), one skin per level, all levels on the **same joint nodes** (one skeleton, one set of clips).
  - `lod0`: the authored parts and materials (the hero path; AVATR's part slots, glass and visor blending). Rigid
    parts (hats, capes) are skinned to their nearest joint with weight 1: identical motion to the parented original.
  - `lod1`, `lod2`: **one primitive, one material** (`<name>_merged`) each, the parts merged (one draw per character
    and level). Untextured materials (glow, glass) are painted as flat 16 px cells from the texture's bottom-right
    corner into a `<texture id>.merged-<rev>.png` atlas, published only when a character needs one and shared by
    every character of that source texture; the others sample their original texture.
  - Per-vertex **`_FLAGS`** on every lod1/lod2 primitive, never on lod0: VEC4, unsigned byte, normalized. R =
    emissive (1 = the vertex belonged to an emissive material), G = the material's authored metallic factor (unset on an
    emissive part: 0, not glTF's default 1; unset otherwise: 1), B = layer (0 today; reserved for
    AVATR's region masks), A = opacity. A glTF application attribute (`_` prefix), so standard viewers ignore it.
    **Babylon 9.26.2 drops `_` attributes**: the TS reader's loader extension (`registerFlagsExtension`, registered
    by `loadAssetContainer`) loads it into vertex kind `flags` (`FLAGS_KIND`); a reader loading a character any other
    way gets no flags.
  - Skinned mesh nodes have no transform (readers ignore it, glTF §3.7.3.3); they are children of their `lodN` group.
  - **Babylon** moves skinned meshes out of their glTF parent, so `KHR_node_visibility` on `lod1`/`lod2` hides
    empty stand-ins only: the TS reader's `loadAssetContainer` hides the meshes themselves and `lodLevels` resolves a
    level's meshes through the stand-ins. A reader that ignores LODs then draws lod0 only, as for props. Switch a
    character per level group (`lodLevels` + `lodIndex`); `applyLods` pairs meshes 1:1 and skips them.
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
| `size` | 1 (32: `ancient`, `sapling`; 34: `small`) | `large`, `ancient`, `sapling`, `small` | `large`: KayKit's `_Large` model. `ancient` (forest `tree_1..7_a` ×2.6, 8–13 m) and `sapling` (`tree_1/3/6_c` ×0.18, 1–1.4 m): derived trees |
| `drop` | 1 | Mystery Monthly drop (`orc_raider`, `black_knight`, …) | Which monthly set |
| `rig` | 1 | `medium`, `large` | Characters and animsets |
| `class` | 3 (8: `building`, `ruin`, `town_wall`, `fence`, `clutter`; 17: `weapon`, `ammo`, `effect`, `emplacement`, `gear`; 28: `water_plant`; 32: `sapling`, `ground_cover`; 33: `pebbles`; 34: `gate`, `signpost`, `bench`, `lantern`) | `tree`, `bush`, `rock`, `grass`, `flower`, `mushroom`, `log`, `tree_cluster`, `landform`, `building`, `ruin`, `town_wall`, `fence`, `clutter`, `weapon`, `ammo`, `effect`, `emplacement`, `gear`, `water_plant`, `sapling`, `ground_cover`, `pebbles`, `gate`, `signpost`, `bench`, `lantern` | Curated: what it is. One per asset. Today on Forest, Hex nature and Resource |
| `shape` | 3 | `broadleaf_round`, `broadleaf_box`, `umbrella`, `conifer_stacked`, `pine`, `bare` | Curated, trees: the silhouette, so a forest can be mixed by shape |
| `biome` | 3 (33: `shore`) | `temperate`, `boreal`, `arid`, `alpine`, `swamp`, `shore` | Curated: biomes the asset fits, **by shape only** (zero or more). Colour is the consumer's choice through `variant:colorN` |
| `use` | 3 (17: `weapon`, `effect`) | `scatter`, `dressing`, `building`, `terrain`, `weapon`, `effect` | Curated: purpose. `scatter` props carry `scatter` hints; `terrain` = landform kits kept out of scatter (Forest hill kit, Hex hills/mountains); Hex tree clusters are `dressing` |
| `kit` | 7 (8: `street`, `camp`) | `lair`, `ruin`, `street`, `camp` | Groups pieces for TERRA's recipes (lairs, ruins, town streets, camps); a piece keeps its own `use`/`class` |
| `style` | 17 | `fantasy` · `modern` · `scifi` · `toy` | Curated kit props (guns, bombs, ammo, effects, emplacements, character kit): the look. Game content filters on `style:fantasy` by default (D19 exception for gun props, Loïc 2026-11-06) |
| `hue` | 31 | vegetation: `green` · `emerald` · `yellow_green` · `blue_green` · `autumn_yellow` · `autumn_orange` · `red` · `pink` · `purple`; rocks: `grey` · `warm_grey` · `blue_grey` · `tan` · `sand` · `red_brown` | Curated `colorN` variants: the column's meaning, MEASURED (the dominant atlas cell under each model's UVs; one label per pack column from the circular-mean hue). Forest: color1 green / grey rock, color2 emerald / red_brown, color3 yellow_green / warm_grey, color4 blue_green / blue_grey, color5 autumn_yellow / tan, color6 autumn_orange / warm_grey (dark), color7 red / sand, color8 pink / red_brown |
| `lightness` | 31 | `dark` · `mid` · `light` | The asset's own dominant-colour lightness |
| `tint` | 45 | `ground` | A neutral (grey) albedo the consumer multiplies by a colour: `ground` = the surface colour under the instance. Carries no `hue` / `lightness` (the measured ones would describe the grey). Multiply in LINEAR space (`albedoColor = toLinearSpace(ground) × gain`, gain ≈ 1.4 brings the ~0.75 grey back to the ground's lightness) |
| `season` | 29 | `autumn` · `winter` · `spring` | Curated nature in a seasonal colouring (Halloween autumn pines), so a consumer places it regionally like colour variants |
| `building` | 8 | `home` `tavern` `blacksmith` `market` `townhall` `church` `shrine` `barracks` `archery` `stables` `workshop` `mill` `mine` `farm` `well` `tower` `castle` `docks` `bridge` `stage` `tent` `scaffolding` | `class:building` (Hex, D20): what the building is |
| `grass_density` | 7 | `field` (≤ 44 triangles), `clump` | `class:grass`: tufts for dense fields vs hero clumps |
| `theme` | 6 | `keep`, `mine`, `quarters` | Dungeon theme (§5.4) |
| `family`, `state` | 6 | base name; `plain` · `decorated` · `broken` · `tablecloth` | Sibling grouping for variety swaps (§5.4) |

## 8. Identity

- **Asset id** `kk.<pack>.<name>[.<variant>]`: lowercase, stable forever. `<name>` is the KayKit file name in snake_case
  with the variant token removed (`Bush_1_A_Color1.gltf` in `Color1/` → `kk.forest.bush_1_a.color1`). Assets built
  later by script: `mm.<area>.<name>`. **Derived assets** (revision 32: a KayKit model rescaled, recoloured by a UV
  remap or set on the ground, `curation/derived.json`): `mm.<pack>.<name>_<suffix>[.<variant>]`, e.g.
  `mm.forest.tree_1_a_ancient.color1`, `mm.mixed1.flax_flower_a_red`; `source.derived_from` names the KayKit id.
  Merged derived assets (revision 33: several KayKit models placed into one, e.g. a pebble patch):
  `mm.<pack>.<name>[.<variant>]`, `source.derived_from` = the first part, `source.derive.merge` lists every part. `derive.yaw` (34): a baked turn about +Y in degrees; `derive.tilt` (42): a lean about +X; `derive.drop_uv` (42): the
  triangles sampling those UV rects removed (a tree's canopy: a snag).
- **Custom assets** (revision 61): models built by our own Blender scripts (`custom/<pack>/<name>.py`, exported by
  `custom/build.py`): asset id `cu.<pack>.<name>`, texture id `cu.<pack>.<image file name>`, `source.collection`
  `"MMORPG custom models (custom/*.py)"`, `source.file` relative to the export folder. Otherwise processed and curated
  like any KayKit source.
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

### Revision 63: 2026-11-08 (custom character, Loïc)
- **Custom characters** *(additive)*: pack `chars` (`Custom Characters/rig_<name>/`), KayKit's split: a `character`
  (mesh + skin, no clips) and an `animset` (skeleton + clips) sharing the skeleton, both tagged `rig:<name>`; custom
  animsets register their rig like the canonical `anim` pack's, so the character's `rig` matches and clips bind by
  joint name as for KayKit. First: `cu.chars.robot_general` + `cu.chars.robot_general_anims` (`rig:robot`, Mixamo
  joint names, 65 joints), a Tripo3D model with KayKit Rig_Medium clips retargeted in Blender (Idle_A, Idle_B, Interact,
  Hit_A, Death_A, Walking_A, Running_A, Jump_Full_Short); world scale 1.9 (1.9 m). Its own PBR textures (base colour,
  normal, metallic-roughness, 1024²), not a KayKit palette, and no LODs, regions or texture-array layer yet.

### Revision 62: 2026-11-08 (TS reader, D26, CLINT)
- **One byte source** *(additive, reader API only; no published file changes)*: `AssetCatalogue.load(base, { fetchBytes })`
  with `FetchBytes = (url) => Promise<ArrayBuffer>` (rejects on any failure). Exposed as `catalogue.fetchBytes`
  (default `networkFetchBytes`) and read by every helper: catalogue and descriptors, `loadAssetContainer` (the GLB as
  bytes; each texture URI it references through the glTF loader's `preprocessUrlAsync` as one memoised blob: URL, so a
  shared pack texture stays one GPU texture), the texture arrays (`createTextureArray`, `createImpostorAtlases`,
  `loadCharacterArrays`, `loadImpostorArray`), and the decoders (with an injected `fetchBytes`, every `_decoders/` file becomes a blob: URL:
  `decodersReady(catalogue)`). `blobUrl(catalogue, url)` is exported for readers loading files themselves.
  `options.fetch` (JSON only) is gone (CLINT switched, 2026-11-08); `AssetCatalogue.fromJson(base, raw, fetchBytes?, onSkip?)`.

### Revision 61: 2026-11-07 (custom pack, Loïc)
- **Custom assets** *(additive)*: a second source next to the KayKit collection, our own Blender models in the KayKit
  style (one palette atlas, one material). Ids `cu.<pack>.<name>`, textures `cu.<pack>.<stem>` (§ ids). First pack
  `steam` (steampunk: an ancient world with engines), first asset `cu.steam.hoverbike` (catalogue 78): `class:vehicle`
  (new class value, collider: an obstacle box), `style:fantasy`, a `light` with `emissive: "flags"` (the firebox grate
  and the two hover-pod glow rings). A reader that filters on `kk.` prefixes misses them; nothing else changes.

### Revision 60: 2026-11-07 (curation, Loïc via mmo-main)
- **Street lanterns glow**: the curated road and town lanterns (`kk.halloween.lantern_hanging`, `lantern_standing`,
  `post_lantern`: every curated `class:lantern`) carry `light` `{pos, radius_m: 8, color: [1, 0.72, 0.4],
  estimated: false, emissive: "flags"}`, their warm glowing core (40 triangles) marked `_FLAGS` R = 1 as the
  revision 56 flames; `pos` = the core's centre. `post_lantern`'s lantern is a child node with a translation: the
  flags sit on that node's primitive (the post's carries none).

### Revision 59: 2026-11-07 (tags)
- `kk.dungeon.rocks_small`: + `theme:cave` (DUNGN's broken-ceiling rubble in caves too).

### Revision 58: 2026-11-07 (colliders, MOTOR's dungeon soak via mmo-main)
- **Ceilings block**: `kk.dungeon.ceiling_tile`, `mm.dungeon.ceiling_tile_broken_a/b` carry one `wall` box, the slab's
  AABB (asset frame y -0.25..0.1: 3.75..4.1 m once anchored at the cell top), the hole included: bodies chaining
  jumps onto 4 m wall tops can no longer walk over the ceiling. `blocking: true`; `walk` stays `none`.
- **Wall torches never block**: `kk.dungeon.torch_mounted` (class torch with `mount.anchor: wall_face`) carries no
  colliders, `blocking: false` (its 0.62 m deep box at 1.62-2.77 m blocked a 0.35 m body in narrow passages).

### Revision 57: 2026-11-07 (additive)
- Catalogue **`impostor_layout`** `{grid, view_px, yaws, elevations_deg, top, width, height}`: the ONE atlas layout
  every impostor of the catalogue shares (today grid 8 x 3, view_px 64, 8 yaws, elevations 0/40 + top: 512 x 192, the
  albedo and normal atlases alike). The build refuses a second layout, so a consumer may put every impostor in one
  array; a layout change is a new format revision. Absent when the catalogue has no impostors.
- TS reader (TERRA: every impostor in one draw): `createTextureArray(scene, catalogue, {width, height, capacity,
  colour: 'srgb' | 'linear', name, maxMip?})`: a fixed-capacity 2D array, storage allocated at the first decoded layer
  (format from transcoding, its mip count), later layers uploaded as they arrive (`add(file)` resolves to the layer;
  the same file, the same layer; rejects when full or on a size / format / mip-count mismatch). `createImpostorAtlases(
  scene, catalogue, {albedoLayers, normalLayers})` = an sRGB albedo array + a LINEAR normal array at the layout's size.
  `linearFormat` (the linear storage of a transcode target). `catalogue.impostorLayout`. C#: not read (render side).
  A capacity over the GPU's `MAX_ARRAY_TEXTURE_LAYERS` throws (WebGL2 guarantees 256; the whole catalogue is 854
  albedo + 126 normal layers, 122.6 MB in BC7: checked in `viewer/impostor-atlas.html`).

### Revision 56: 2026-11-07 (additive + curation)
- **Emissive flames** (mmo-dungn via mmo-main): `light.emissive: "flags"` (§5.4) on the 11 lit props; their lod0
  primitive carries `_FLAGS` (VEC4 u8 normalized, the §6 layout: R emissive, G metallic = the material's, B 0, A 1),
  R = 1 on the flame. `light.pos` = the flame's centre, `estimated: false`. Props keep one mesh and one material (D21).
  Load through the TS reader (its loader extension reads `_FLAGS`; Babylon drops `_` attributes otherwise) and
  shade with `applyFlagsShading` or the consumer's own R-emissive shader.
  - `kk.dungeon.torch_lit`, `candle_lit`, `candle_thin_lit`: their own flame (54 triangles, the atlas's saturated
    warm texels) marked.
  - `kk.dungeon.torch_mounted` (no flame in KayKit): `torch_lit`'s flame set on the basket's top. The 7 Halloween
    candles (`candle`, `candle_melted`, `candle_thin`, `candle_triple`, `plaque_candles`, `shrine_candles`,
    `skull_candle`: wicks only): `candle_lit`'s flame on every wick (measured: small dark islands nothing stands
    over), UVs shifted onto the same flame gradient strip of the Halloween atlas.
- `kk.dungeon.scaffold_pillar_wall_torch` / `scaffold_pillars_connected_torch`: **no `light`** and no `use:light`
  (a bracket without a torch head or flame); place `kk.dungeon.torch_lit` on them.
- `kk.dungeon.rocks_small`: + `theme:keep`, `theme:quarters` (broken-ceiling debris in every theme).
- Readers: TS `light.emissive`; C# `LightInfo.Emissive`.

### Revision 55: 2026-11-07 (additive)
- Collider shape **`obb`** (upright oriented box, `doc/design/ASSET/11-obb-colliders.md`): `{role, shape: "obb", center,
  half: [hx, hy, hz], axis_x: [x, z]}`. `half` is along the box's own axes (x along, y up, z across); `axis_x` is its
  local +x in asset space, a unit vector written once at float32; local +z = `[-axis_x[1], axis_x[0]]`. No angle is
  stored: readers use only + − × (identical bytes in C# and TS); a quarter turn maps `[a, b]` to `[b, −a]`. Roles
  apply as to boxes.
- **`colliders_aabb`**: a descriptor whose `colliders` hold an `obb` also carries the full axis-aligned set (the
  structure raster); a consumer that cannot read `obb` uses it. Pieces without an `obb` carry none.
- Readers: TS `Collider.half` / `axis_x`, `Descriptor.colliders_aabb`, `obbLocal` / `obbWorld` / `obbContains`;
  C# `ColliderInfo.Half` / `AxisX` / `ObbLocal` / `ObbWorld` / `ObbContains`, `Descriptor.CollidersAabb`. Both test
  the convention on the same asymmetric 3-4-5 case.
- First user: `mm.dungeon.wall_diagonal` (rev 2): three `obb` walls (core |z| ≤ 0.25 full height; plinth and cornice
  bands |z| ≤ 0.5), `axis_x` [0.70710677, −0.70710677]; its 31-box raster is now `colliders_aabb`. Build gate
  `obb_check`: the mesh's wall body lies within the OBBs + 0.1 m, and no OBB is larger than the mesh + 0.05 m.
  DUNGN's raster: a cell is blocked where an OBB footprint overlaps its interior (strict, edges on a boundary do
  not block).

### Revision 54: 2026-11-07 (additive)
- Diagonal wall `mm.dungeon.wall_diagonal` (DUNGN B item): a 45° wall from cell corner to cell corner, the (+x, -z)
  to (-x, +z) diagonal, 5.66 m: three `wall_half` merged and squashed 6 % along the run (unseen; stretching one wall
  41 % showed). Cell slot, cell centre, `symmetry: half` (a quarter turn gives the other diagonal), `walk: blocked`,
  `use:wall_diagonal`, `class:wall_plain`. 816 tris. Colliders: the structure raster's 0.25 m staircase along the
  diagonal (31 `wall` boxes, ~1.1 m band, no gap along its length; both far corners of the cell free). The 135°
  joint with a straight wall is the kit `pillar` on the vertex: it hides the butt ends.

### Revision 53: 2026-11-07 (additive)
- Pit edges `mm.dungeon.floor_tile_large_pit` and `_pit_corner` (DUNGN B item): `floor_tile_large` broken along a
  jagged line about 0.6 m past the cell centre toward +z (and +x for the corner); beyond it nothing (the pit). A cliff
  face runs one level down (4 m) under each break, with a 15 cm ledge 1.2 m down. Cell slot, `walk: auto` (the floor
  is what the structure raster finds: the kept part), `symmetry: none` (rotate it so +z faces the pit),
  `use:pit_edge`, `kit:ruin`. 598 / 848 tris (catalogue 67: cliffs double-sided, closed from both sides). The pit
  cells themselves stay empty: DUNGN's (a lower level, or a dark floor far below). Build gate `crumble_check`: rays
  from the pit side hit the cliff all along each break down to its foot, nothing lies under the floor away from a
  break, no slivers.
- Reader notes (TERRA, via mmo-main): the TS impostor shader (`createImpostor`) has **no fog hook**: a consumer
  with fog derives its own shader (TERRA's `terraFogMix`) or applies fog after. Because it writes coverage into
  alpha for alpha-to-coverage, **create the Babylon `Engine` with `alpha: false`**: on the default alpha canvas the
  browser composites the soft edges over the page (light halos that `readPixels` does not see). The ASSET viewers
  all do. **Arrays are sRGB-stored** (`loadImpostorArray`, `createImpostorAtlases`, the character arrays: `SRGB8_ALPHA8_*`):
  sampling returns linear colour, so a shader derived from `createImpostor` for an array must drop its `toLinear`
  (the plain KTX2 texture comes back encoded; the array does not). Decoding twice darkened TERRA's impostors to
  79/110/58 against 86/128/73 for the meshes (mmo-terra, 2026-11-07); without it 86/129/73.

### Revision 52: 2026-11-07 (additive)
- Broken ceilings `mm.dungeon.ceiling_tile_broken_{a,b}` (DUNGN B item): the dungeon `ceiling_tile` with a ragged
  hole (a: ~1.7 m across, off-centre, cutting one beam; b: ~1.1 m near a corner), the rim capped through the slab.
  Tile as `ceiling_tile` (cell slot, offset +4 m, walk none) but `symmetry: none` (the hole is not symmetric);
  `use:ceiling`, `class:ceiling`, `kit:ruin`. 500 / 272 tris. No colliders (ceilings are not walked). Rubble
  under the hole is DUNGN's to place (`rubble_half`, `rubble_large`).

### Revision 51: 2026-11-07 (additive)
- Secret door `mm.dungeon.wall_secret` (DUNGN B item): the plain dungeon `wall` with the brick field of its middle
  2 m (y 0.4-3.2 m) cut out as a child node `wall_secret_panel` (cut faces capped; plinth and cornice stay: open, it
  reads as a doorway with a lintel and a 0.4 m sill), `tile.opening: door`, `use:secret_door`, `class:door`.
  `opening_part: {node: wall_secret_panel, motion: swing, hinge: [-1, 0, 0], axis: [0, 1, 0], open_deg: [-90, 90],
  secret: true}`: the panel swings on the -x jamb, the consumer picks the side. Colliders: in the middle 2 m
  the panel's volume is `door` (open = removed), the plinth under it a `floor` sill (0.38-0.40 m), the cornice over it
  `wall`; the jambs `wall`. Catalogue 64 (catalogue 63 swung the full height). Closed it looks exactly like `wall`.
  The stopgap `wall_cracked` (revision 43) stays.
- Build gate (no field change): a piece with an `opening_part` must block its whole length when closed: at every x
  in |x| <= 1.5 m a `wall`, `door` or `obstacle` box spans the knee-to-waist band (from <= 0.85 m to >= 1.0 m), or the
  build fails (`colliders.closed_gaps`). Open doorways without a leaf are passages and are not checked.

### Revision 50: 2026-11-07 (additive)
- Market stalls `mm.hex.market_stall_{a,b}.{blue,green,red,yellow}` (TERRA towns, B item 4): 3.0 x 2.0 and
  3.8 x 2.2 m, about 3 m tall, 120-140 tris, Hex atlas, double-sided. Four posts, a plank counter at the front
  (+z), crates of produce on it, a striped awning in the team colour sloping to the back. New `class:stall`,
  `use:dressing`, `kit:street`. Colliders: one `obstacle` box for the counter and goods, one per post, all cut at
  2 m; the awning blocks nothing (a customer stands under it, the vendor behind the counter).

### Revision 49: 2026-11-07 (additive)
- Ferns `mm.forest.fern_{a,b,c}.color1-8` (TERRA B item 3): 6-8 long narrow pinnate fronds arching out of
  the crown, 0.5-0.75 m tall, 1.1-1.8 m across, 154-176 tris, double-sided; new `class:fern` (walk-through,
  scatter `fern`: spacing 1.2 m, slope ≤ 40°, not normal-aligned), `biome:` temperate, boreal, swamp; lod0
  only, no impostor. The autumn colour columns are turning bracken.
- Leaf litter at a new revision: the bed is flatter (1 cm relief, rim flush with the ground).

### Revision 48: 2026-11-07 (additive)
- Leaf litter `mm.forest.leaf_litter_{a,b,c}.color1` (TERRA B item 2): 0.8 / 1.1 / 0.95 m patches, 64 tris, a
  ragged bed of rotted leaves (bark browns) under 13 loose folded autumn leaves (yellow, orange, red) that
  spill past it; `class:litter` (walk-through), scatter `litter` (spacing 2.5 m, slope ≤ 30°), `hue:autumn_orange`
  (one asset, no colour variants), `biome:` temperate, boreal, swamp, lod0 only, no impostor.

### Revision 47: 2026-11-07 (additive)
- Ground-cover patches redone after mmo-main's critique of revision 46 (one stamped symmetric star, flat):
  `mm.forest.ground_cover_{a..e}.color1-8` (d and e new; a/b/c at a new revision) are irregular leafy
  rosettes: 4-7 broad lobes of uneven width and length, an occasional missing lobe, an off-centre heart, half
  the lobe tips lifted 5-20 cm (they catch the light at grazing angles), double-sided; 36-54 tris. New class
  `litter` in the vocabulary (walk-through, scatter `litter`) for the leaf litter that follows.

### Revision 46: 2026-11-07 (additive)
- Builder assets (B items, Loïc's go): geometry generated by script (`scripts/builders.py`) on an existing
  kit atlas and material, one per colour variant of a reference model; `source.derive.build` records the
  builder and its parameters (`source.derived_from` = the reference). Their material may be `doubleSided`.
- Ground-cover patches `mm.forest.ground_cover_{a,b,c}.color1-8` (TERRA B item 1): 1.2 / 2 / 3 m, 0.16–0.28 m
  tall, 48 tris, a low faceted leafy mat with a scalloped rim; `class:ground_cover`, scatter `ground_cover`,
  `lod0` only and no impostor (curation keys `lod` and `impostor: false`).

### Revision 45: 2026-11-07 (additive)
- Neutral grass for TERRA's per-instance ground tint (item 4b): `mm.forest.grass_{2_a,2_b,1_b}_singlesided_neutral.color1`
  (14 / 42 / 42 tris), the source's leaf swatch moved onto the forest atlas's bottom grey gradient row (tip 200, base
  174 grey); same atlas and material as the source. New tag `tint:ground` (§7) replaces their `hue` / `lightness`;
  derived option `tint`. Catalogue 56 (catalogue 55 carried them with the source's `hue:green`).

### Revision 44: 2026-11-07 (additive)
- Cave walls (DUNGN pick 3), `theme:cave`, `class:wall_cave`, colour variants of the forest rocks:
  `mm.forest.cave_wall_{a,b,c}.*` (edge pieces, covers [-x, +x], two tall rocks merged along the 4 m half-edge and
  squashed in the piece frame to fit the 1 m wall band: ≤ 1.04 m deep, reaching ≤ 0.48 m past each vertex (inside the 0.5 m joint overlap),
  3.8–4.0 m tall) and `mm.forest.cave_joint.*` (vertex piece, covers [] like `pillar`, 1 × 4 × 1 m). Tile blocks and
  structure colliders measured like the dungeon kit. Derived options `scale_xyz` (a per-axis squash of the merged
  piece) and `prop_curation: false` (a derived TILE takes no prop curation from its parts).

### Revision 43: 2026-11-07 (additive)
- DUNGN's kit picks (09-dungn-kit-gaps.md):
  - secret-door stopgap: `wall_cracked` carries `use:secret_door` and `tile.opening_part` `{node, motion: slide,
    axis: [0, -1, 0], travel_m: 4, secret: true}` (the whole piece sinks into the floor); its middle 2 m is a `door`
    collider;
  - crypt set, `theme:crypt`: Halloween coffins, graves, shrines (altars), bones, ribcage, skulls, grave markers,
    plaques, candles (lights), Mixed Bag chains (`class:chain`, walk-through; the hanging chains mount at 2.2 m);
    sarcophagus `mm.halloween.coffin_sarcophagus` (the coffin's wood recoloured to stone);
  - `theme:mine` on miners' furniture (tables, benches, chairs, stools, beds; not tablecloths or bookcases);
  - `use:ceiling` on the connected scaffold beams.
- `form:snag` / `form:lean` / `form:fallen` on the revision-42 tree forms (TERRA weights them without matching ids).
- Catalogue 53 (catalogue 52 superseded for 28 pieces): tile rules now apply in order, the later rule winning per
  tag; `drop_tags` were summed and always won, so `theme:mine` never reached the miners' furniture in catalogue 52.

### Revision 42: 2026-11-07 (additive)
- Vegetation variety (TERRA's picks from the candidate sheets): `mm.forest.tree_{1..7}_a_snag.color1` (canopy dropped,
  `season:dead`, impostors), `mm.forest.tree_{1..7}_a_fallen.color1` (the snag laid down, 15 % sunk, `class:log`
  scatter), `mm.forest.tree_{1..7}_a_lean.color1` (tilted 12°, impostors). Derived options `drop_uv` (remove the
  triangles sampling a UV rect) and `tilt` (degrees about +X); `uv_remap` gains a face filter (`faces: {normal_min_y,
  share}`, unused by published assets). `season` gains `dead`.

### Revision 41: 2026-11-07 (fix)
- **Regression fix (catalogue 49, DUNGN):** `wall_gated`'s opening was filled with two full-height walls and its sill
  lost: revision 40's vertical-panel fill took a cell's vertical faces as ONE min-max range, so the plinth face
  (0–0.38 m) and the cornice face (3.3–4 m) read as a panel across the opening. Vertical faces are now merged y
  intervals; a gap fills only when one face covers it. The gate's sill is a `floor` step again.
- **Build gate:** every door / gate / arch piece is probed across its opening (x −0.4, 0, +0.4): only a `door` collider
  may stand between the walk surface and 2 m, and the walk steps at most 0.4 m (§5.6). A violation fails the build.

### Revision 40: 2026-11-07 (fixes + reader)
- **Impostor shimmer (TERRA):** the bake dilates colour into EVERY transparent texel at EVERY mip level (it filled 4
  rings at level 0 only: deeper transparent texels kept black and lower mips pulled it into foliage edges: dark
  speckles at 300–800 m); all 840 impostors re-baked. The TS reader's impostor shader writes sharpened coverage
  (`(a − 0.5) / fwidth(a) + 0.5`) and `enableAlphaToCoverage(mesh, material)` turns alpha-to-coverage on around its
  draws (MSAA engines): foliage edges antialias instead of flipping per pixel. Materials derived from the impostor
  shader (TERRA's array variant) call `enableAlphaToCoverage` too.
- Sockets: `feet` moves to `root` at [0, 0, 0] (on `hips` it bobbed 5–16 cm under the ground walking; a build check
  keeps each rig's root on the ground ±1 cm through idle and walk); `chest` and `head_top` verified (AVATR, 39/39 and
  37/39: monstrosity / orcbrute sit 4.5–7.5 cm above their posed head, accepted).
- DUNGN: `wall_arched` is a blind (relief) arch: `opening` removed, `class:wall_deco`, one solid wall collider (the
  recessed panel left a 2.2 m gap). A sill under an opening (`wall_gated`'s base moulding, 0.376 m) is `floor`, not
  `wall`: a step over the threshold. **Walk contract exception:** door and gate sills step up to 0.4 m (MOTOR /
  DUNGN decide the step-up; the other walk surfaces keep the 0.2 m guarantee). Structure colliders fill every gap
  inside a column of a `walk: blocked` piece without an opening, gaps lower than a passage (2 m) in the others, and
  gaps a vertical panel spans.

### Revision 39: 2026-11-07 (additive)
- Clip `excluded`, `additive_ok`, `displacement` (§5.2, AVATR A4 item 2). C# `ClipInfo.Excluded/AdditiveOk/Displacement`,
  TS `Clip.excluded/additive_ok/displacement`.
- Sockets `head_top` (top of the head part, headwear excluded), `chest` (the body's front surface at the chest),
  `feet` (the ground under the hips) on the 39 characters (§5.2 sockets; AVATR A4 item 3); `socket_verified: false`
  until AVATR checks them.

### Revision 38: 2026-11-07 (additive + fix)
- `tile.opening_part` (§5.4): door leaves swing about their measured hinge; the `wall_gated` portcullis is split into its
  own node `wall_gated_portcullis` and lifts by the opening height. C# `TileInfo.OpeningPart`, TS `Tile.opening_part`.
- Fix: a `door` collider only where a moving part fills the opening. `wall_doorway_sides` (a 5 × 4 m door box over a free
  junction passage) and `wall_doorway_tsplit` (a free passage) had door boxes blocking them; both are passable now.

### Revision 37: 2026-11-07 (additive + fixes)
- Clip `category`, `upper_ok`, `events` on every animset clip (§5.2, AVATR A4 item 1): 161 clips; footsteps measured
  from contacts, hits and releases from peak speeds, the `cancel` window a rule. C# `ClipInfo.Category/UpperOk/Events`,
  TS `Clip.category/upper_ok/events`.
- Code review fixes (revisions 33-36): stair profiles cut before a wall at the top end; an up- and a down-facing face at
  the same height cancel whatever their order (a phantom solid under ridges); a vertical step in a deck is a wall, not
  an 84° ramp; floors under a doorway kept and the `door` box limited to the wall's depth (doorway and gated doors were
  1.0 m deep, now 0.5 m); stair ramps measured from the mesh's edge (the raster overshot by up to 0.25 m);
  `side_overlap_m` across the climb for X stairs; 190 curated props (furniture, storage, loot, debris, shelves, mine
  tools, torches, banners, tableware, candles, keys) gain colliders or `blocking: false`; derived transforms on a `.glb`
  source fail instead of publishing it unchanged; a derived asset of an excluded source stays uncurated; no `-0.0`.
  TS `Collider.role` gains `door`.
- **World scale per object class (D15), TERRA's find:** every Hex non-building prop carried the Hex BUILDING scale
  (×8.9: barrel 1.88 m, cart 6.86 m tall). `curation/scale.json` gains ordered `rules` (regex per id, last match over the
  pack): Hex small props ×4.73 (barrel 1.0 m), carts and siege ×3.11 (cart 2.4 m), wood / stone fences ×2.72 / ×4.84
  (1.5 / 1.3 m); map-scale Hex pieces keep 8.9. A **plausible height range per class** (`props.json`
  `height_m_by_class`, chibi-world sizes: KayKit props are ~1.5–2× real next to its 2.2–2.5 m chibis) is checked on
  every curated prop of every pack after the scale: out of range, or a class without a range, fails the build.
- Dungeon dressing (curated by the tile rules: barrels, tables, beds, chests, shelves…) takes the same class collider
  rules as props (DUNGN/MOTOR: they had none); grid pieces with `walk: none` too (scaffolds: structure colliders).
- Structure colliders see posts under beams: vertical faces running from the floor up to a floating solid's underside
  fill it down to the floor (scaffold pillars had no collider: the beam hid their top face).

### Revision 36: 2026-11-07 (additive)
- Colliders on the Hex buildings (§5.6 buildings): 116 buildings, exterior shells, no door gaps (no interiors).
- Structure colliders merge heights by `floor(height / tolerance)` on mm-rounded values: float noise of a millimetre
  split groups before (one 6 × 6 m wall came out as 5 boxes); some dungeon tiles have fewer boxes.

### Revision 35: 2026-11-07 (additive + semantic)
- Collider shape `ramp` (role `floor`) and role `door` (§5.6); the walk contract (0.2 m between walk surfaces, stair
  ramps through the nosings). C# `ColliderInfo.From/To/Width`, TS `Collider.from/to/width`. Role `ramp` withdrawn
  (never published).
- Bridges re-measured: the deck is a piecewise-linear fit of its height (0.1 m residual): a few ramps and slabs instead
  of 155 boxes (the 3 derived bridges bumped).
- Colliders on the dungeon grid pieces (§5.6 structure pieces): walls with true extents (plinth, cornice, lintel),
  floors, one `door` box per doorway/gate opening, stairs as a ramp + landing + capped body.
- Fix: the `walk` ramp of `stairs_walled`, `stairs_wall_left/right` (published 4 → 4) and `stairs_wood_decorated`
  (0 → 0) was wrong: the stair profile averaged every upward face near each end, so side walls running the stair's
  length pulled the bottom up. All are 45° stairs from 0 to 4 m; `from_m` / `to_m`, `footprint` levels and the
  connectors' levels change for them (DUNGN: re-read those four).

### Revision 34: 2026-11-07 (additive)
- **`style` on every curated asset** (D19 positive filter): props, dungeon tiles and the 39 curated characters carry
  exactly one `style:` tag (a per-id rule's, else the pack default; characters `fantasy`). Query `style:fantasy`
  instead of excluding packs. Uncurated assets (raw index, excluded packs city/furniture/space) carry none.
- Town curation (TERRA): Halloween plain fences and pillars (`class:fence`), gates (`class:gate`: `wooden_gate` open
  frame, `arch_gate` / `fence_gate` closed iron leaves), signposts (`class:signpost`), a bench (`class:bench`),
  lanterns incl. the lamp post (`class:lantern`); all `use:dressing`, `kit:street`. Jack-o'-lantern, skull and
  decorated pieces stay uncurated.
- Bridges: `mm.hex.building_bridge_{a,b}_road.neutral` (stone road bridge, 17.8 m span along z, 3.4 m deck, humped
  to 2.2 m, piers 8.9 m down into a river bed) and `mm.hex.building_bridge_a_foot.neutral` (half scale, `size:small`:
  8.9 m span, 1.7 m deck). The KayKit bridges cross their hex tile at 30°, which axis-aligned boxes cannot follow:
  the derived copies are turned (`derive.yaw` -30) so the span runs along z; the KayKit ids keep no colliders.
- Colliders (§5.6) for gates (posts and lintel as `wall` boxes, the opening stays free; a closed leaf: one
  `obstacle`) and bridges (`floor` slabs following the deck height, i.e. a stepped hump, `wall` parapets, and the
  structure under the deck as `wall`).
- Catalogue 43 (catalogue 42 superseded for the 3 bridges): catalogue 42 cut the deck into 1 m slabs, which stepped
  up to 0.75 m on the ramps (~37°). The deck is now sampled every 0.1 m and grouped while it stays within 0.1 m:
  **no step between deck slabs exceeds 0.2 m** (measured 0.17 m), the steep ramps get short slabs, the flat top
  up to 2 m ones (155 boxes per road bridge).

### Revision 33: 2026-11-07 (additive)
- Catalogue 41 (catalogue 40 is superseded: it gave the pebble patches vegetation hues, `hue:green`; they use the rock
  names now). Derived batch 2 (TERRA shores and meadows):
  - pebble patches `mm.forest.pebbles_{a,b}.*` (~1 m / 1.6 m, 9 / 14 stones, colour variants), `class:pebbles`,
    walk-through, scatter class `pebbles`, biomes shore + temperate, boreal, alpine, arid. First **merged** derived
    asset (§8): `source.derive.merge`;
  - driftwood `mm.resource.wood_log_b_driftwood` (×1.4, bark and cut face recoloured grey-taupe, 20 % sunk),
    `class:log`, `biome:shore`;
  - white flax `mm.mixed1.flax_flower_{a,b}_white` (meadow range now red, yellow, pink, purple, white).
- Beach rocks: `biome:shore` on the forest `rock_5_*` (smooth rounded boulders; sand colour = `hue:sand`). 64
  descriptors at a new revision, no new ids.
- `biome:shore`, `class:pebbles`; `derive.uv_remap` may be a list.
- Not derived: ferns. Hex `waterplant_a` (the recolour candidate) reads as three broad leaves, not fronds: a B item.

### Revision 32: 2026-11-06 (additive)
- **Derived assets** (§8, TERRA plan (a)): KayKit models rescaled / recoloured / grounded, no modelling, published
  like any curated prop (LODs, impostors, colliders, colour variants collapsed). Batch 1, catalogue 39, 106 ids:
  - ancient trees `mm.forest.tree_{1..7}_a_ancient.*` ×2.6 (8–13 m), `size:ancient`, scatter class `tree_ancient`,
    impostors (+ impostor arrays);
  - saplings `mm.forest.tree_{1,3,6}_c_sapling.*` ×0.18 (1–1.4 m), `class:sapling`, `size:sapling`, walk-through;
  - fallen logs `mm.resource.wood_log_{a,b}_fallen` ×1.6 (2.2 m long), `class:log` scatter, 15 % sunk into the
    ground (`derive.sink`: the source's origin is the log's centre);
  - ground cover `mm.forest.grass_{1,2}_d_singlesided_patch.*` ×2.2 (1.2–2 m), `class:ground_cover`, LOD + impostor;
  - flax recolours `mm.mixed1.flax_flower_{a,b}_{red,yellow,pink,purple}` (petal UV remap onto another swatch).
- `source.derived_from` / `source.derive` (§5.1); `size:ancient` / `size:sapling`; `class:sapling` /
  `class:ground_cover`; scatter classes `tree_ancient`, `sapling`, `ground_cover`.
- `hip.r` / `hip.l` `socket_verified`: AVATR checked all 39 characters with rot ∘ `sheath_rot`. Correction: they were
  already published `true` since revision 29, against that entry's "hips NOT verified"; no bytes change now.

### Revision 31: 2026-11-06 (additive)
- `hue` + `lightness` tags on curated colour variants (§7), measured (`scripts/swatches.py`). The neutral grey rock
  TERRA asked for already exists: `hue:grey` (forest rocks color1). 1 584 descriptors at a new revision.

### Revision 30: 2026-11-06 (additive)
- `impostor_arrays` + per-member `impostor_array` / `impostor_layer` (§4.2), catalogue only; TS reader
  `loadImpostorArray`.

### Revision 29: 2026-11-06 (additive + fix)
- Colliders with roles, pick shapes, `blocking` on curated props (§5.6), catalogue `blocking`.
- Impostors for scatter bushes and rocks taller than 1.5 m (TERRA: far bushes were most of the triangles and draws).
- Sockets: `hip.r` / `hip.l` rotation [1, 0, 0, 0] (blade down; identity held swords blade up) and per-prop
  `weapon.sheath_rot` (§5.5); hips NOT verified (AVATR re-checks); `back` verified.
- `season` tag namespace (`autumn` on the Halloween pines). TS reader: `FlagsMaterialPlugin` registered for clone().

### Revision 28: 2026-11-06 (additive)
- Nature set widened for TERRA: forest `tree_6` (broadleaf_box) and `tree_7` (umbrella) with impostors; Halloween
  dead trees (bare, lair) and autumn pines (conifer_stacked); `class:water_plant` (Hex waterlilies, waterplants,
  cattails; lilies' origin at the water surface); flax flowers (`flower`), a mushroom, upright stumps (`log`), all
  `use:scatter` with LODs; camp (split logs, log stack, campfire) and farm (pumpkins, hay) dressing; gravestone (lair).
  New scatter classes `flower`, `mushroom`, `log`, `water_plant` (§4.2 `scatter`).
- D21: Mystery Monthly packs (no pack atlas: each drop ships its own textures) group by texture, like kit props.

### Revision 27: 2026-11-06 (additive)
- `texture_arrays.<key>.max_mip` (§4.2), catalogue only. TS reader: `loadCharacterArrays`, `characterLayer`,
  `textureTransformOf` (`@mmorpg/asset/babylon`).

### Revision 26: 2026-11-06 (additive)
- Animset clip metadata (§5.2): `loop`, `contacts`, `locomotion`, `natural_speed_mps`, `direction`, `speed_source`,
  `speed_note`, from AVATR's clip analysis (`curation/clips.json`). Speeds only on locomotion clips (attack foot
  shuffles are drift); flight-phase runs get a stride estimate. The animsets at a new revision (descriptors only).

### Revision 25: 2026-11-06 (fix)
- The face-preserving LOD budget (revision 22) also protects headwear that FRAMES the face: seen first from the front
  over >= 15 % of the eye band (proto.dummy's helmet eye holes, knight's helmet and visor, skeleton helmets and hood,
  bear hats, ninja headband); brimmed hats above the eyes are not.
- Part slots, sockets and the face test now measure the RIGIDIZED character (rigid capes, wings, hats baked into the
  bind frame, as in the LODs): `back` and `overhead` move on 7 characters (vampire's back outside its wings,
  skeleton overheads above their hats); verified sockets (hands, hips) unchanged. 11 characters at a new revision.

### Revision 24: 2026-11-06 (additive)
- `variant_of` + `variant_uv_offset` on curated colour variants (§4.2), catalogue only (descriptors and GLBs unchanged).

### Revision 23: 2026-11-06 (fix + additive)
- `sockets.back.rot` = [-0.6744, -0.2126, 0.2126, 0.6744] (−90° about X then 35° about Z: the prop runs up-left
  across the back; yaw 180° made it stick out behind). `socket_verified: true` on hand.r/l and hip.r/l of all 39
  (AVATR's sheath check); `back` re-checked next, `overhead` unverified.
- `weapon.hand_scale_by_rig` on the 34 held props (§5.5).
- Character lod2 simplification is seam-preserving (no `-sp`; skeleton_rogue's hood had UVs dragged into the next
  swatch); only a stalled body falls back to it (frostgolem, plantwarrior lod1). 39 characters + 34 props at a new
  revision.

### Revision 22: 2026-11-06 (fix)
- Character lod1 / lod2 keep the face (Loïc): the head group (slots `head` + `face`: eyes, jaw, glasses, masks) is
  simplified apart with a tighter error ladder; the build measures, per face-feature UV cell, the front-projected
  area kept against lod0 and takes the first budget keeping >= 80 % (the last step leaves the head unsimplified).
  The 39 characters at a new revision (GLBs and `render.lods` triangles change; the merged levels stay one draw).

### Revision 21: 2026-11-06 (additive)
- `texture_arrays` + per-character `texture_array` in the catalogue (§4.2), and the KTX2 layer files. Catalogue
  only: descriptors and GLBs unchanged (the GLBs still reference the PNG atlases).

### Revision 20: 2026-11-06 (additive)
- `part_slots` and `sockets` on the 39 curated characters (§5.2), shapes agreed with AVATR via mmo-main;
  `weapon.sheath` (§5.5). `grip_verified: true` on the 9 platformer bombs (checked at `hand_scale` 0.35).
- Characters and held props at a new revision (descriptors only).
- Readers: TS and C# types for both blocks and `sheath`.

### Revision 19: 2026-11-06 (additive)
- `weapon.grip_verified: true` on 26 held props: AVATR M1 checked each in its published hand and family pose on
  `kk.adv.rogue` (orientation and placement, one front view; few-cm offsets not checked). The identity grip holds.
- `weapon.hand_scale` (§5.5): 0.35 on the 8 `kk.platformer.bomb*`, which stay thrown fantasy weapons; their grip stays
  unverified until checked at that scale. The 34 held props at a new revision (descriptors only).

### Revision 18: 2026-11-06 (labels)
- `regions` on the 7 characters kept by D19 (engineer, ninja, werewolf_man, caveman, clanker, hoarder, magicalgirl):
  AVATR's labels. clanker (robot) has no remappable region by design (metal and accent: tint and scale only).
  werewolf_man's new cells join `kk.mm4.werewolf_a`; the wolf's reviewed cells unchanged. The 7 at a new revision
  (descriptors only).

### Revision 17: 2026-11-06 (additive)
- **Gun and kit props curated** (Loïc): 52 props with `style:` (§7), LODs, and a `weapon` block on held ones (§5.5):
  firearms, crossbows and bolts, bombs and grenades, ammo, muzzle flashes and laser beam (`effect`), turret base and
  cannons (`emplacement`), and the kept characters' kit (engineer wrench, ninja katana and shuriken, caveman axe, club
  and spear, hoarder sword and backpack, magical girl wand). `marksman_rifle` stays uncurated (2 textures, packing
  undecided).
- **D19 characters**: 7 more curated (engineer, ninja, werewolf_man, caveman, clanker, hoarder, magicalgirl) with
  LODs and `_FLAGS`; 6 dropped (`curation/characters.json` `dropped`). Their `regions` are published once AVATR labels
  them; `regions` appears only when every sampled cell is labelled.
- **Metal rule** (AVATR): a cell sampled only by metallic materials is `metal`; a contradicting label fails the build
  unless kept explicitly. Paladin cell 384,0 `shirt` → `metal`.
- TS reader: `Descriptor.weapon`, `WeaponBlock`, catalogue `weapon`.

### Revision 16: 2026-11-06 (labels)
- AVATR's corrections on `kk.mm4.paladin_texture_a` (paladin, paladin_with_helmet): cell 512,0 (gold armour and
  helmet) `shirt` → `metal`; cell 128,0 (dark grey, sampled only by `Paladin_Head`) `metal` → `hair`. Both
  characters at a new revision (descriptors only).

### Revision 15: 2026-11-06 (additive)
- `regions.cells[].base_lum`, `top`, `bottom` (§5.2), linear light, measured on the atlas the merged levels sample.
  AVATR's remap no longer fetches atlas PNGs. The 32 characters at a new revision (descriptors only).

### Revision 14: 2026-11-06 (additive)
- `regions` on the 32 curated characters (§5.2): AVATR's labels (`curation/regions.json`, one set per source texture)
  over ASSET's segmentation (fitted swatch grid, 08-characters.md §2.1). The publish fails if a sampled cell is
  unlabelled. Descriptors only: the 32 characters at a new revision, GLB bytes unchanged.
- TS reader: `Descriptor.regions`, `Region`.

### Revision 13: 2026-11-06 (fix)
- lod0 of a curated character: an emissive material that leaves `metallicFactor` unset gets it written as 0 (the
  skeletons' `Glow`), so lod0 renders as the merged levels' `_FLAGS` say: no change at the LOD switch. The 6 skeleton
  characters at a new revision.

### Revision 12: 2026-11-06 (semantic)
- `_FLAGS` G = the source material's **authored** metallic factor. Where the material does not set it: 0 on an emissive
  part (was glTF's default 1), 1 otherwise. Changes the 6 skeleton characters (`Glow` was emissive and metallic) at a
  new revision; `paladin_metallic` (unset, not emissive) stays metallic, as rendered at lod0. lod0 materials unchanged (revision 13 aligns them).

### Revision 11: 2026-11-06 (additive)
- **Curated characters (§6)**: the 32 medieval-fantasy characters of `curation/characters.json` at a new revision,
  `processed: true`, with `lod0` (authored parts) / `lod1` / `lod2` (merged, one draw) and `render.lods` (`error_m` =
  gltfpack error × the character's extent). The 13 ambiguous ones wait for D19.
- `_FLAGS` per-vertex attribute on the merged levels, and the TS reader hook that loads it (§6). This replaces the
  `COLOR_0` mention in revision 10's reader note: flags in `COLOR_0` would tint every standard renderer.
- Character textures are no longer embedded: each is a shared texture (`<texture id>-<rev>.png`, in `textures`),
  `render.embedded_textures` 0; plus the `<texture id>.merged-<rev>.png` atlases where a character has untextured
  materials. Readers resolve them by relative URI as for props.
- TS reader: `registerFlagsExtension`, `FLAGS_KIND`, `hideSkinnedStandIns` (applied by `loadAssetContainer`), and
  `lodLevels` resolves skinned levels (§6). Load characters through the reader, or apply both yourself.
- Simplification: a level keeping more than 60 % of lod0's triangles (flat-shaded parts) is redone permissive; only
  `frostgolem`'s lod1 today (64 %).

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
