# @mmorpg/asset — TS reader of the ASSET published set

Contract: [`../ASSET_FORMAT.md`](../ASSET_FORMAT.md). Two entries:

| Import | What | Depends on |
|---|---|---|
| `@mmorpg/asset` | `AssetCatalogue`: load, query by kind/tags, URLs, descriptors | nothing |
| `@mmorpg/asset/babylon` | `loadAssetContainer`, `applyLods`, `lodLevels` / `lodIndex`, `bindClipsByName`, `configureDecoders` | `@babylonjs/core` + `@babylonjs/loaders` 9.26.2 (peer) |

## Install

Until the client workspace exists, a prototype links the sources:

```json
"dependencies": { "@mmorpg/asset": "file:../../ASSET/reader-ts", "@babylonjs/core": "9.26.2", "@babylonjs/loaders": "9.26.2" }
```

**Required with a `file:` link — one Babylon copy.** The reader's sources resolve `@babylonjs/*` from
`ASSET/node_modules` (the ASSET workspace installs Babylon for its own viewer), so without this the app gets two copies
and the reader's one has no glTF plugin ("No plugin or fallback for .glb"). In the consumer's `vite.config.ts`:

```ts
export default defineConfig({ resolve: { dedupe: ['@babylonjs/core', '@babylonjs/loaders'] } });
```

`loadAssetContainer` refuses a scene from another Babylon copy (`DuplicateBabylonError`) instead of failing later.

## Use

```ts
registerBuiltInLoaders();                        // @babylonjs/loaders/dynamic
scene.useRightHandedSystem = true;               // D12, before any load
const catalogue = await AssetCatalogue.load('http://127.0.0.1:5300/');
const [id] = catalogue.query({ kind: 'prop', tags: ['class:tree', 'biome:boreal'] })[0]!;
const container = await loadAssetContainer(scene, catalogue, id);  // configures the self-hosted decoders once
container.addAllToScene();
applyLods(container, await catalogue.descriptor(id));             // per-mesh LOD; thin instances: lodLevels + lodIndex
```

Decoders (meshopt, KTX2) come from `asset serve` (`/_decoders/babylon-<version>/`), never from a CDN.

## Pitfalls

- **`mesh.clone()` shares geometry** (Babylon): thin-instance buffers set on two clones of one mesh collide (the last
  `thinInstanceSetBuffer` wins for both). Call `clone.makeGeometryUnique()` before giving a clone its own thin
  instances (found by DUNGN).
- **`bindClipsByName`** drops the channels whose target the character lacks (an animset's own mannequin mesh, a joint
  missing on that character); Babylon would otherwise dereference a null target on `start()`.
- The reader is `erasableSyntaxOnly` clean (no parameter properties, enums or namespaces): a consumer may keep that flag.
