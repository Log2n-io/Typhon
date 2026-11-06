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

| # | Deliverable | Unblocks |
|---|---|---|
| A0 | `ASSET_FORMAT.md` rev 1 (catalogue + descriptor kinds §3 + tags), `asset index` v0 catalogue over raw KayKit, `asset serve`, TS reader v0 | TERRA, DUNGN, AVATR start |
| A1 | Asset browser | everyone sees what exists |
| A2 | Curated pipeline for props + nature (meshopt, LODs, footprints, scatter hints, colliders with roles) | TERRA beauty/perf measurements |
| A3 | Dungeon tiles: grid + connectors validated on the whole Dungeon Pack | DUNGN |
| A4 | Characters + animsets: joint-name binding, parts, sockets, clip metadata | AVATR |
| A5 | Release/fetch + lock; S3 upload path drafted for INFRA | fresh clone works |

Acceptance for A0: a prototype loads any KayKit model by id through the TS reader from `asset serve`, with no path
to `C:\media` in its code.

## 8. Open points for the session

- Merge clips per rig vs separate animset files (measure).
- KTX2 vs PNG for KayKit's tiny atlases (measure bytes and GPU memory).
- How LODs are cut for already-low-poly KayKit models (maybe LOD1 only, or impostors for trees at distance).
- Frames: right-handed everywhere (D12) — descriptors are read verbatim; `ASSET_FORMAT.md` states the frame and the
  heading convention once.
