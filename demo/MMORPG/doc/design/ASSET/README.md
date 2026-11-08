# ASSET — asset pipeline

**Owner:** `mmo-asset` — [session](https://claude.ai/code/session_01UCUesuR1Hj7eNCNHrUVj6y), coordinated by `mmo-main`

**Date:** 2026-11-06
**Status:** Draft — scope and contract for the ASSET session; the session refines §5–§7 into its own design before coding
**Depends on:** nothing. **Consumed by:** TERRA, DUNGN, AVATR prototypes now; RENDR, SHARD, MOTOR later.

> ASSET is not a prototype. It is the first module built for real, and it defines **the way to work** with 3D content
> for the whole project: every model, texture, animation and collider the game uses goes through it, and nothing else
> reads `C:\media\…` or a raw glTF.

---

## 1. Inputs

- **The Complete KayKit Collection v8** (`C:\media\The Complete KayKit Collection v8`, CC0, 1.5 GB, 25 packs).
  Per pack: `Assets/gltf` (glTF + `.bin` + one gradient atlas PNG), duplicates in fbx/obj (ignored), `.blend` sources
  for characters.
- Facts measured on 2026-11-06 (blender-models + mmo-main):
  - Characters share **`Rig_Medium` / `Rig_Large`**, 23 joints, including `handslot.l/r` (weapon attach points).
  - Character GLBs ship **no clips**; ~165 clips live in separate per-rig GLBs (`KayKit Character Animations 1.1`,
    plus Adventurers and Skeletons sets). **Joint order differs** between character and animation GLBs: bind by
    joint **name**, never by index.
  - Characters are modular (separate meshes per accessory/part).
  - One small atlas per pack or per character (colour picked by UV). One material per pack ⇒ instancing and merging
    are cheap.
  - Many props exist in colour variants (`Color1..n`, `blue/green/neutral`) and `_Large` sizes.
- Later: assets built by script in Blender (SWG way: one re-runnable builder script per asset, never hand-modelled).

## 2. Outputs (the contract)

The published set, one flat folder, same principles as SWG `ASSET_FORMAT.md` (rev 15), which ASSET starts from:

| File | Mutable | Content |
|---|---|---|
| `catalogue-<N>.json` | no | Every asset: id, rev, kind, files, sha256, tags. What a server pins and a client loads |
| `catalogue.json` | yes | Pointer to the latest catalogue (tools only) |
| `<id>-<rev>.json` | no | Descriptor (kind-specific, §3) |
| `<id>-<rev>.glb` | no | Render: meshopt + quantization, LOD0..n nodes |
| `<tex>-<rev>.ktx2` | no | Textures (KayKit atlases are tiny; KTX2 or PNG decided by measurement) |
| `<id>_icon<size>-<rev>.png` | no | Icons (inventory, editor palettes) |

Authority = GitHub Release zip (deterministic, sha256 in a lock file). Browsers = S3 + CloudFront later (D10);
locally `asset serve` (§6).

**Format document:** `demo/MMORPG/ASSET/ASSET_FORMAT.md`, revisioned, changelog **before** publishing (SWG rule).
Readers refuse an unknown `schema`, ignore unknown fields, never guess unknown enum values.

## 3. Descriptor kinds (what the prototypes need)

Every descriptor: `id`, `rev`, `kind`, `pack`, `tags[]`, `bounds` (AABB, metres, glTF frame +Y up), `pivot`,
`lods[]` (`tris`, `error_m` — characters included, SWG lesson), `materials` (atlas id).

| Kind | Extra fields | First consumer |
|---|---|---|
| `prop` | `footprint` (2D polygon or box on the ground plane), `colliders[]` **with role** (`wall`/`floor`/`ramp`/`obstacle`) + separate `pick[]` shapes, `variants` (colour/size siblings), `scatter` hints (min spacing, slope tolerance, align-to-normal, random yaw/scale range) | TERRA |
| `building` | as `prop` + `portals[]`, `spawns[]`, `interactions[]` (later) | TERRA (towns) |
| `tile` | `grid` (cell size, footprint in cells), `connectors[]` per edge (type: wall/open/door/stairs-up/down, level), `floor_height`, rotation set allowed | DUNGN |
| `character` | `rig` (`medium`/`large`), `parts[]` (slot: body/head/hat/cape/…; mesh node names), `sockets` (`handslot.l/r`, head…), `forward`, palette/texture variants | AVATR |
| `animset` | `rig`, `clips[]` (name, duration, loop, root motion yes/no, category: locomotion/combat/tools/social…, events e.g. footstep/hit frame) | AVATR |
| `weapon`/`item` | `grip` socket transform, `kind` (1h/2h/bow/staff/shield…) | AVATR, later ITEMS |

Joint-name binding of clips is the pipeline's job: an `animset` declares its rig and the joint names it drives; a
character's rig declares the same names. Whether clips are merged per rig or kept separate is decided by the session
with a measurement (bytes, load time).

## 4. Identity and revisions

- **Asset id:** `kk.<pack>.<name>[.<variant>]`, lowercase, stable forever (e.g. `kk.forest.tree_1a.color2`,
  `kk.dungeon.wall_doorway`, `kk.adv.knight`). Scripted assets later: `mm.<area>.<name>`.
- **Revision = an integer decided by the ASSET owner** (Loïc, 2026-11-06), bumped in `revisions.json` and announced
  with each catalogue version. The publisher guards it: a published name never gets new bytes ("Unbumped"), and
  `asset bump <texture>` cascades to every GLB naming that texture, so a bump stays one decision.

## 5. Curation: the way to work

- **The repository holds a curation manifest, not files.** `ASSET/curation/*.yaml` (or json) lists which KayKit
  files become which ids, with tags, kind, overrides (pivot fix, scale, collider shapes, scatter hints). Adding an
  asset = a reviewed manifest edit + a pipeline run. No hand-copied file ever.
- **Tags are the API for procedural modules.** TERRA asks "trees for biome temperate, spacing ≥ 4 m", DUNGN asks
  "tiles of theme crypt with connectors open+door"; neither knows a file name. The tag vocabulary is part of
  `ASSET_FORMAT.md`.
- **Validation is automatic** (`asset validate`): every manifest entry resolves, bounds sane, colliders inside bounds,
  tile connectors on grid, rig joint names complete, clip names unique, LOD error monotonic.
- **Asset browser** (web, first deliverable after the catalogue): grid of every asset with search by tag, 3D preview
  with overlays (bounds, footprint, colliders by role, pick shapes, sockets, tile connectors, LOD switch, clip player).
  It is how a human checks the pipeline and how the prototypes' sessions discover what exists.

## 6. Tooling

| Command | Does |
|---|---|
| `asset index` | **v0 catalogue** straight from the raw KayKit glTF (no processing): ids, bounds, tri counts, tags from folder names, `processed: false`. Delivered **first** so prototypes start on day 1 |
| `asset build [ids…]` | Curated pipeline: import → (headless Blender job if needed) → gltfpack meshopt/quantize → LODs → textures → descriptor → catalogue N+1 |
| `asset validate` | §5 checks; non-zero exit on failure |
| `asset serve` | Local static server of the published folder (CORS on, immutable headers) on a fixed port — what every prototype points at |
| `asset release / fetch` | Deterministic zip ↔ GitHub Release, pinned by sha256 in `assets.lock.json` (SWG `assets.py`) |

Readers: **TS package** (load catalogue, query by tag, resolve URL, Babylon load helpers incl. joint-name clip binding)
and **C# library** (catalogue + descriptors, for TERRA/DUNGN generators). Both generated from or tested against the
same JSON schema.

Blender (blender-models' lessons): Blender 5.2.2 at `C:/Program Files/Blender Foundation/Blender 5.2/blender.exe`;
MCP only for inspection and builder-script authoring; **exports and heavy jobs headless** (`-b --python`, params by
env vars); `view_layer.update()` before reading world matrices; write image paths with `/`; scripts as files, not
inline PowerShell. Characters/animations bypass Blender where possible (SWG `th_character.py` re-orients bones and
resamples clips through a Blender round trip).

## 7. Milestones

Status (kept current with the work, Loïc's rule): ✅ done · 🔄 in progress · ⏸️ blocked (reason) · no mark = not started.
Revision numbers are `ASSET_FORMAT.md` format revisions; the catalogue version is the current one.

| # | Deliverable | Unblocks | Status |
|---|---|---|---|
| A0 | `ASSET_FORMAT.md` rev 1 (catalogue + descriptor kinds §3 + tags), `asset index` v0 catalogue over raw KayKit, `asset serve`, TS reader v0 | TERRA, DUNGN, AVATR start | ✅ rev 1; C# reader too (`Mmorpg.Asset`, shared fixtures); `asset serve` concurrent + keep-alive (64-GET test) |
| A1 | Asset browser | everyone sees what exists | ✅ `viewer/` (filters, preview, clip player, scale check); review pages `chars.html`, `d19.html`, `guns.html` |
| A2 | Curated pipeline for props + nature (meshopt, LODs, footprints, scatter hints, colliders with roles) | TERRA beauty/perf measurements | 🔄 meshopt, LODs (+ vertices, rev 9), footprints, scatter hints ✅ rev 3–4; Hex buildings ✅ rev 8 (D20); colour variants as base + `variant_uv_offset` ✅ rev 24; nature set widened for TERRA ✅ rev 28 (flowers, mushroom, stumps, water plants, tree_6/7, autumn and dead trees); derived assets batch 1 ✅ rev 32 (ancient trees, saplings, fallen logs, ground-cover patches, flax recolours; `curation/derived.json`); derived batch 2 ✅ rev 33 (pebble patches, driftwood, white flax, `biome:shore` beach rocks; ferns need a B item); town curation ✅ rev 34 (Halloween fences, gates, signposts, bench, lanterns; road bridge + footbridge); `style` on every curated asset ✅ rev 34; 🔄 colliders with roles: props + trees ✅ rev 29, gates + bridges ✅ rev 34, `ramp` shape + `door` role + dungeon grid pieces ✅ rev 35 (95 tiles), Hex buildings ✅ rev 36 (116 shells, no door gaps: no interiors); dungeon dressing + scaffolds ✅ rev 37. A2 colliders done; Hex prop scale per object class + per-class height check ✅ rev 37; TERRA variety (snag, fallen, lean) ✅ rev 42; cave walls for DUNGN ✅ rev 44; neutral ground-tint grass (`tint:ground`, TERRA 4b) ✅ rev 45; builder (B) assets, Loïc's go 2026-11-07: ground-cover patches ✅ rev 46–47 (redone after mmo-main's critique), leaf litter ✅ rev 48–49, ferns ✅ rev 49, market stalls ✅ rev 50, DUNGN secret door ✅ rev 51 (catalogue 64), broken ceiling ✅ rev 52, pit edge ✅ rev 53 (catalogue 67), diagonal walls ✅ rev 54–55 (catalogue 69, OBB colliders: 11-obb-colliders.md): all B items done |
| A2b | Impostors for curated trees (05-impostors.md) | TERRA far field | ✅ rev 5; perf series done in D22 window #1; one-draw impostors ✅ rev 57 (catalogue 72: `impostor_layout` contract + build gate, TS `createImpostorAtlases` / `createTextureArray`; whole catalogue 854 + 126 layers, 122.6 MB BC7, checked on GPU) |
| A3 | Dungeon tiles: grid + connectors validated on the whole Dungeon Pack | DUNGN | ✅ rev 6 (`tile`, `mount`, `light`); ceilings block + wall torches walk-through ✅ rev 58 (catalogue 73, MOTOR soak); street lanterns glow ✅ rev 60 (catalogue 75); emissive flames ✅ rev 56 (catalogue 70–71: 11 lit props, `_FLAGS` R on the flame, `light.pos` on it; flames grafted on `torch_mounted` and the 7 Halloween candles; scaffold brackets lose `light`; `flames-lit-props.jpg`) |
| A4 | Characters + animsets: joint-name binding, parts, sockets, clip metadata | AVATR | 🔄 joint-name binding + `parts` ✅ rev 1–2; **part slots + sockets ✅ rev 20** (39 characters, `weapon.sheath`; sockets await AVATR's visual check); **clip metadata ✅ rev 26 + rev 37** (rev 37: `category`, `upper_ok`, `events` footstep/hit/release/cancel; rev 39: `excluded`, `additive_ok`, `displacement`, sockets `head_top`/`chest`/`feet` (unverified until AVATR checks); A4 complete except `grip_secondary` (only if Loïc adopts 2H IK); loop, contacts, locomotion speeds: contacts or stride estimate); mannequin stripping not started |
| A4a | Character LODs: lod0 parts, lod1/lod2 merged (one draw), `_FLAGS`, reader hooks, lod0 validation (08-characters.md §1) | AVATR crowds | ✅ rev 11–13, 39 characters after D19 (rev 17) |
| A4b | Region cells: segmentation, AVATR labels, `regions` + linear colours, metal rule (§2) | AVATR remap | ✅ rev 14–18, all 39 characters |
| A4c | Held props: guns + kit, `style:` tags, `weapon` block, grips, `hand_scale` (§5) | AVATR, game content | ✅ rev 17, 19, 20: 52 props, all 34 held grips verified (bombs at `hand_scale` 0.35), `sheath` |
| A4d | Character textures as KTX2 arrays (512² / 1024², D14) | RENDR memory | ✅ rev 21 + 27: 22 × 512² + 7 × 1024² layers (worst 3.7/255), manifest + `max_mip`; reader `loadCharacterArrays` (BC7/ASTC sRGB, 17.5 MB, checked in `viewer/arrays.html`) |
| A5 | Release/fetch + lock; S3 upload path drafted for INFRA | fresh clone works | 🔄 `asset.py release` / `fetch` + `assets.lock.json` built and round-trip tested (catalogue 35: 167 MB, 9 529 files); ⏸️ upload to a GitHub Release needs Loïc's go; 🔄 S3 path drafted for INFRA (`10-s3-delivery.md`: credential-free `s3-plan` + INFRA executor), plan format to agree before building |
| A6 | Custom models in the KayKit style (Blender scripts `custom/<pack>/<name>.py`, `custom/build.py` export, `cu.<pack>.<name>` ids) | steampunk content (Loïc) | 🔄 rev 61, catalogue 78: pipeline source + `cu.steam.hoverbike` (4 268 tris, one material on the RPG Tools palette, firebox + pod glow `_FLAGS`, box collider); rev 63, catalogue 81: custom characters, `cu.chars.robot_general` (Tripo3D, Mixamo rig) + `_anims` (8 KayKit clips retargeted in Blender, `custom/chars/_retarget.py`); next assets on Loïc's pick |

Acceptance for A0: a prototype loads any KayKit model by id through the TS reader from `asset serve`, with no path
to `C:\media` in its code.

## 8. Open points for the session

- Merge clips per rig vs separate animset files (measure).
- KTX2 vs PNG for KayKit's tiny atlases (measure bytes and GPU memory).
- How LODs are cut for already-low-poly KayKit models (maybe LOD1 only, or impostors for trees at distance).
- **Walkable slopes are stepped floors (contract assumption, mmo-main 2026-11-07).** Colliders are axis-aligned
  boxes only, so a sloped walk surface (bridge decks today, dungeon stairs/ramps next) is a run of `floor` slabs; the
  pipeline guarantees no step between consecutive slabs exceeds 0.2 m (bridges measured 0.17 m), i.e. walkable for a
  mover with step-up ≥ 0.25 m. MOTOR does not exist yet: when it defines its step-up, check this bound; a sloped
  `ramp` shape (an oriented box or a plane) may replace the steps later and cut the box count (155 per road bridge).
  Correction: mmo-main's estimate of ~0.25 m steps was off; catalogue 42's 1 m slabs stepped up to 0.75 m on the
  ~37° ramps, fixed in catalogue 43. **Superseded by revision 35:** a `ramp` collider shape exists now (mmo-main asked
  not to defer it), bridges and stairs use it; the 0.2 m guarantee and the step-up ≥ 0.25 m assumption stand
  (ASSET_FORMAT §5.6 walk contract). Stair ramps run through the nosings, so a mover stands up to one riser (0.5 m)
  above the tread behind it: MOTOR should snap feet to the ramp, not the treads.
- Frames: right-handed everywhere (D12) — descriptors are read verbatim; `ASSET_FORMAT.md` states the frame and the
  heading convention once.
