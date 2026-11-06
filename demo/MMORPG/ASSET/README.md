# ASSET — the asset pipeline

Every model, texture, animation and collider the MMORPG uses goes through here; nothing else reads the KayKit
collection or a raw glTF. Design: [`../doc/design/ASSET/README.md`](../doc/design/ASSET/README.md).
Contract for readers: [`ASSET_FORMAT.md`](ASSET_FORMAT.md).

**Git holds only text**: scripts, the contract, the curation manifest, `revisions.json`. The published bytes (`build/`),
Blender scenes (`blender/`) and tools are gitignored; the published set ships as GitHub Release zips (A5).

| Path | What |
|---|---|
| `scripts/asset.py` | The `asset` CLI (Python 3.11+, standard library only) |
| `scripts/gltfio.py` | glTF/GLB reading, GLB writing, triangles/bounds/footprint/skins/clips |
| `scripts/measure_textures.py` | KTX2 vs PNG measurements (`doc/design/ASSET/01-texture-format.md`) |
| `scripts/tests/` | `python -m unittest discover -s scripts/tests` |
| `curation/scale.json` | World-scale factors (D15): city ×5.3, hex ×8.9, everything else 1 |
| `curation/props.json` | Prop tags (`class`, `shape`, `biome`, `use`) and scatter hints, by id rules |
| `curation/tiles.json` | Dungeon Pack tiles (`tile`, `mount`, `light`, tags), by id rules; geometry measured by `scripts/tiles.py` |
| `decoders.lock.json` | Babylon decoders (meshopt, KTX2) pinned with SHA-256; fetched into `decoders/`, served by `asset serve` |
| `revisions.json` | Revision of every asset and texture. Decided and bumped by the ASSET owner |
| `reader-ts/` | `@mmorpg/asset`: catalogue reader (`.`) and Babylon helpers (`./babylon`) |
| `Mmorpg.Asset/` | C# reader, same API, for the C# generators (TERRA, DUNGN). In `../Mmorpg.slnx`; `Asset.slnx` for focused work |
| `test-fixtures/` | JSON both readers' tests read: one contract, two readers |
| `viewer/` | Asset browser (A1): filters, preview with bounds + 1 m grid + axes, clip player, scale check (`?scale=<pack>[&with=<id>,…]`) |

## Use

```
python scripts/asset.py fetch-decoders            # pinned Babylon decoders (decoders.lock.json) into decoders/
python scripts/asset.py index --source "C:/media/The Complete KayKit Collection v8"   # or set KAYKIT_ROOT
                                                   # curated LODs need gltfpack 1.3: --gltfpack or env GLTFPACK
                                                   # (cached in build/cache: unchanged inputs are never rebuilt)
python scripts/asset.py serve                      # http://127.0.0.1:5300/catalogue.json (+ /_decoders/)
npm install && npm run viewer                      # http://127.0.0.1:5301/?id=kk.adv.knight
dotnet test Asset.slnx                             # C# reader
```

From a TS prototype: depend on `@mmorpg/asset`, then

```ts
const catalogue = await AssetCatalogue.load('http://127.0.0.1:5300/');
const trees = catalogue.query({ kind: 'prop', tags: ['class:tree', 'biome:boreal', 'use:scatter'] });
const container = await loadAssetContainer(scene, catalogue, trees[0][0]);   // scene.useRightHandedSystem = true first
```

From C#: reference `Mmorpg.Asset`, then
`var cat = await AssetCatalogue.LoadAsync(new DirectoryAssetSource(dir));` (or `HttpAssetSource`), and
`cat.Query(new AssetQuery { Kind = AssetKind.Prop, Tags = ["class:tree", "biome:boreal"] })`.

## Curation

The **raw catalogue** covers the whole KayKit collection as shipped (`processed: false`). The **curated set** is what
consumers pulled in through `curation/`: tags, scale, scatter hints, and the processing. Rules (Loïc, 2026-11-06):

- **LODs, meshopt and KTX2 are built only for curated assets**, never for the raw 4 519. An asset is curated when a
  consumer needs it: TERRA's scatter classes, DUNGN's tiles, AVATR's characters… Trees go first.
- **Builds are incremental**: only new or changed curated assets are processed; unchanged inputs are never rebuilt.
- Readers can rely on it: `render.lods` empty ⇔ not curated yet (ASSET_FORMAT §5.1).
- Adding to the curation is a reviewed edit of `curation/*.json`, an index run, and the revisions of the assets whose
  published files change, bumped and announced.

## Changing what is published

1. Edit what changes (a curation file, a script). Run `python scripts/asset.py index`: if published names would get new
   bytes it refuses (`Unbumped`) and lists their ids in `build/unbumped.txt`.
2. Decide: `python scripts/asset.py bump <id>…` or `bump @build/unbumped.txt` (a texture id also bumps every GLB naming
   it). A new asset starts at 1 by itself.
3. `index` again: writes the new names and the next `catalogue-<N>.json`.
4. Changelog entry in `ASSET_FORMAT.md` first if the format changes; announce the catalogue version to `mmo-main`.

Tests: `npm test` (TS reader), `dotnet test Asset.slnx` (C# reader), the Python unittest above.
