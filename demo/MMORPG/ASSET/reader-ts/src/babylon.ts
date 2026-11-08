/**
 * Babylon.js helpers over the asset catalogue. The scene must be right-handed (D12, ASSET_FORMAT §2): data is used
 * verbatim, nothing is mirrored here.
 *
 * - Decoders (meshopt now, KTX2 later) are self-hosted by `asset serve` under `<assets>/_decoders/babylon-<version>/`
 *   and configured on the first load, never fetched from Babylon's CDN. Call `configureDecoders` yourself only to point
 *   at another copy.
 * - LODs (ASSET_FORMAT §5.1, `render.lods`): consumers never touch node visibility; `applyLods` wires them.
 */
import type { AnimationGroup } from '@babylonjs/core/Animations/animationGroup';
import type { AssetContainer } from '@babylonjs/core/assetContainer';
import { AbstractEngine } from '@babylonjs/core/Engines/abstractEngine';
import { LoadAssetContainerAsync } from '@babylonjs/core/Loading/sceneLoader';
import { MeshoptCompression } from '@babylonjs/core/Meshes/Compression/meshoptCompression';
import type { AbstractMesh } from '@babylonjs/core/Meshes/abstractMesh';
import { Mesh } from '@babylonjs/core/Meshes/mesh';
import type { Node } from '@babylonjs/core/node';
import { KhronosTextureContainer2 } from '@babylonjs/core/Misc/khronosTextureContainer2';
import type { Scene } from '@babylonjs/core/scene';
import type { Geometry } from '@babylonjs/core/Meshes/geometry';
import type { VertexBuffer } from '@babylonjs/core/Buffers/buffer';
import type { GLTFLoader } from '@babylonjs/loaders/glTF/2.0/glTFLoader';
import { registerGLTFExtension } from '@babylonjs/loaders/glTF/2.0/glTFLoaderExtensionRegistry';
import type { AssetCatalogue, Descriptor, FetchBytes } from './catalogue';

/** glTF animations do not start on load: the caller decides what plays. */
const LOAD_OPTIONS = { pluginOptions: { gltf: { animationStartMode: 0 /* NONE */ } } } as const;

export class LeftHandedSceneError extends Error {
  override readonly name = 'LeftHandedSceneError';
}

let decodersRoot: string | null = null;

/** Vertex buffer kind of the `_FLAGS` attribute (ASSET_FORMAT reader notes): vec4 floats in [0, 1], R emissive,
 * G metallic, B texture layer, A opacity. Read with `mesh.getVerticesData(FLAGS_KIND)`. */
export const FLAGS_KIND = 'flags';
const FLAGS_ATTRIBUTE = '_FLAGS';
let flagsRegistered = false;

interface LoaderInternals {
  _gltf: { accessors: ({ index: number } & object)[] };
  _loadVertexDataAsync(context: string, primitive: Primitive, mesh: Mesh): Promise<Geometry>;
  _loadVertexAccessorAsync(context: string, accessor: object, kind: string): Promise<VertexBuffer>;
}
interface Primitive { attributes: Record<string, number | undefined> }

/**
 * Babylon's glTF loader reads a fixed attribute list and drops `_`-prefixed ones. This loader extension loads
 * `_FLAGS` into the `flags` vertex buffer: it re-enters the default path with `_FLAGS` removed (so it does not recurse
 * into itself), then adds the buffer. It relies on two private loader methods (`_loadVertexDataAsync`,
 * `_loadVertexAccessorAsync`): `registerFlagsExtension` throws if a Babylon upgrade removes them, and the reader test
 * pins them.
 */
export function registerFlagsExtension(): void {
  if (flagsRegistered) return;
  flagsRegistered = true;
  registerGLTFExtension('mmorpg_flags', false, (loader: GLTFLoader) => {
    const l = loader as unknown as LoaderInternals;
    if (typeof l._loadVertexDataAsync !== 'function' || typeof l._loadVertexAccessorAsync !== 'function') {
      throw new Error('mmorpg_flags: Babylon GLTFLoader internals changed (_loadVertexDataAsync / _loadVertexAccessorAsync)');
    }
    return {
      name: 'mmorpg_flags',
      enabled: true,
      dispose() {},
      _loadVertexDataAsync(context: string, primitive: Primitive, mesh: Mesh): Promise<Geometry> | null {
        const index = primitive.attributes[FLAGS_ATTRIBUTE];
        if (index === undefined) return null;
        const rest: Record<string, number | undefined> = { ...primitive.attributes };
        delete rest[FLAGS_ATTRIBUTE];
        return l._loadVertexDataAsync(context, { ...primitive, attributes: rest }, mesh).then(async (geometry) => {
          const accessor = l._gltf.accessors[index]!;
          const vb = await l._loadVertexAccessorAsync(`/accessors/${index}`, accessor, FLAGS_KIND);
          geometry.setVerticesBuffer(vb, (accessor as { count?: number }).count);
          return geometry;
        });
      },
    } as unknown as ReturnType<Parameters<typeof registerGLTFExtension>[2]>;
  });
}

/**
 * Points Babylon's run-time decoders at a self-hosted copy (pinned to this Babylon version). Absolute URL: the KTX2
 * decoder runs in workers created from blob: URLs, against which a relative URL resolves to nothing.
 */
export function configureDecoders(baseUrl: string): void {
  const root = new URL(baseUrl.endsWith('/') ? baseUrl : `${baseUrl}/`, globalThis.location?.href).href;
  applyDecoderUrls((f) => root + f);
  decodersRoot = root;
}

function applyDecoderUrls(url: (file: DecoderFile) => string): void {
  MeshoptCompression.Configuration = { decoder: { url: url('meshopt_decoder.js') } };
  KhronosTextureContainer2.URLConfig = {
    jsDecoderModule: url('babylon.ktx2Decoder.js'),
    wasmUASTCToASTC: url('ktx2Transcoders/1/uastc_astc.wasm'),
    wasmUASTCToBC7: url('ktx2Transcoders/1/uastc_bc7.wasm'),
    wasmUASTCToRGBA_UNORM: url('ktx2Transcoders/1/uastc_rgba8_unorm_v2.wasm'),
    wasmUASTCToRGBA_SRGB: url('ktx2Transcoders/1/uastc_rgba8_srgb_v2.wasm'),
    wasmUASTCToR8_UNORM: url('ktx2Transcoders/1/uastc_r8_unorm.wasm'),
    wasmUASTCToRG8_UNORM: url('ktx2Transcoders/1/uastc_rg8_unorm.wasm'),
    jsMSCTranscoder: url('ktx2Transcoders/1/msc_basis_transcoder.js'),
    wasmMSCTranscoder: url('ktx2Transcoders/1/msc_basis_transcoder.wasm'),
    wasmZSTDDecoder: url('zstddec.wasm'),
  };
  // Without BC7/ASTC, RGBA32 (PNG's cost and quality) rather than ETC/BC1 through a 456 KB transcoder (01-texture-format).
  KhronosTextureContainer2.DefaultDecoderOptions.useRGBAIfASTCBC7NotAvailableWhenUASTC = true;
}

/** URL -> blob: URL of its bytes read through the catalogue's FetchBytes (D26), per byte source; never revoked (bounded
 *  by the catalogue's files, and Babylon may read a URL again). */
const blobUrls = new WeakMap<FetchBytes, Map<string, Promise<string>>>();

const MIME: Record<string, string> = { js: 'text/javascript', wasm: 'application/wasm', ktx2: 'image/ktx2', png: 'image/png' };

/** A blob: URL holding `url`'s bytes, read once through `catalogue.fetchBytes` (D26; exported for readers loading files
 *  themselves). The MIME type comes from the extension (wasm streaming compilation requires application/wasm). */
export function blobUrl(catalogue: AssetCatalogue, url: string): Promise<string> {
  let byUrl = blobUrls.get(catalogue.fetchBytes);
  if (!byUrl) {
    byUrl = new Map();
    blobUrls.set(catalogue.fetchBytes, byUrl);
  }
  const cache = byUrl;
  let p = cache.get(url);
  if (!p) {
    const ext = (url.split(/[?#]/)[0] ?? '').split('.').pop()?.toLowerCase() ?? '';
    p = catalogue.fetchBytes(url).then((b) => URL.createObjectURL(new Blob([b], { type: MIME[ext] ?? 'application/octet-stream' })));
    p.catch(() => cache.delete(url)); // a failed read may be retried
    cache.set(url, p);
  }
  return p;
}

/** The decoder files `asset serve` publishes under `_decoders/babylon-<version>/`. */
export const DECODER_FILES = [
  'meshopt_decoder.js', 'babylon.ktx2Decoder.js', 'zstddec.wasm', 'ktx2Transcoders/1/uastc_astc.wasm',
  'ktx2Transcoders/1/uastc_bc7.wasm', 'ktx2Transcoders/1/uastc_rgba8_unorm_v2.wasm', 'ktx2Transcoders/1/uastc_rgba8_srgb_v2.wasm',
  'ktx2Transcoders/1/uastc_r8_unorm.wasm', 'ktx2Transcoders/1/uastc_rg8_unorm.wasm', 'ktx2Transcoders/1/msc_basis_transcoder.js',
  'ktx2Transcoders/1/msc_basis_transcoder.wasm',
] as const;
type DecoderFile = (typeof DECODER_FILES)[number];
let decodersPending: Promise<void> | null = null;

/**
 * Configures the decoders once (revision 62). With an injected FetchBytes (D26) every decoder file is read through it
 * and configured as a blob: URL (absolute, so the KTX2 workers resolve it); otherwise the served copy's URLs, as
 * before. A `configureDecoders` call made by the application first wins.
 */
export function decodersReady(catalogue: AssetCatalogue): Promise<void> {
  if (decodersPending) return decodersPending;
  if (decodersRoot !== null) return Promise.resolve();
  const root = catalogueDecodersUrl(catalogue);
  if (!catalogue.injectedFetchBytes) {
    configureDecoders(root);
    return Promise.resolve();
  }
  const pending = Promise.all(DECODER_FILES.map((f) => blobUrl(catalogue, root + f))).then((urls) => {
    const byFile = new Map<string, string>(DECODER_FILES.map((f, i) => [f, urls[i]!]));
    applyDecoderUrls((f) => byFile.get(f)!);
    decodersRoot = root;
  });
  pending.catch(() => {
    decodersPending = null;
  });
  decodersPending = pending;
  return pending;
}

export class DuplicateBabylonError extends Error {
  override readonly name = 'DuplicateBabylonError';
}

/**
 * The scene must come from the SAME `@babylonjs/core` module instance this reader imports. Consumed through a `file:`
 * link, the reader's sources resolve Babylon from `ASSET/node_modules`, a second copy with no glTF plugin registered
 * ("No plugin or fallback for .glb"). Fix in the consumer's Vite config:
 * `resolve: { dedupe: ['@babylonjs/core', '@babylonjs/loaders'] }`.
 */
function assertSingleBabylon(scene: Scene): void {
  if (!(scene.getEngine() instanceof AbstractEngine)) {
    throw new DuplicateBabylonError(
      "two copies of @babylonjs/core: the scene's engine is not from the reader's Babylon. Add " +
        "resolve.dedupe: ['@babylonjs/core', '@babylonjs/loaders'] to your Vite config (reader-ts README, Install)",
    );
  }
}

/** The decoder copy `asset serve` publishes next to a catalogue. */
export function catalogueDecodersUrl(catalogue: AssetCatalogue): string {
  return `${catalogue.baseUrl}_decoders/babylon-${AbstractEngine.Version}/`;
}

/**
 * Loads an asset by id into an `AssetContainer` (not added to the scene). Instantiate it with
 * `container.instantiateModelsToScene()` or add it with `container.addAllToScene()`; curated assets carry LOD levels,
 * see `applyLods`.
 *
 * Every GLB is fetched from the catalogue's one folder URL, so a shared pack texture resolves to one URL and Babylon
 * keeps one GPU texture per file (SWG finding).
 */
export async function loadAssetContainer(scene: Scene, catalogue: AssetCatalogue, id: string): Promise<AssetContainer> {
  assertSingleBabylon(scene);
  if (!scene.useRightHandedSystem) {
    throw new LeftHandedSceneError('set scene.useRightHandedSystem = true before loading assets (D12)');
  }
  registerFlagsExtension();
  await decodersReady(catalogue);
  // D26: the GLB and every texture it references are read through catalogue.fetchBytes. The GLB as bytes (rootUrl =
  // the catalogue folder, so texture URIs resolve as before); each referenced URL becomes one memoised blob: URL, so a
  // shared pack texture stays one URL and one GPU texture.
  const bytes = new Uint8Array(await catalogue.fetchBytes(catalogue.glbUrl(id)));
  const container = await LoadAssetContainerAsync(bytes, scene, {
    rootUrl: catalogue.baseUrl,
    pluginExtension: '.glb',
    name: catalogue.glbUrl(id),
    pluginOptions: {
      gltf: { ...LOAD_OPTIONS.pluginOptions.gltf, preprocessUrlAsync: (url: string) => blobUrl(catalogue, url) },
    },
  });
  hideSkinnedStandIns(container);
  return container;
}

const LOD_GROUP = /^lod\d+$/;

/**
 * Babylon moves a skinned mesh out of its glTF place (under the skeleton root's parent) and leaves an empty
 * TransformNode of the same name where the glTF node was. So a character's `lod1` group holds only stand-ins, and
 * `KHR_node_visibility` hides the stand-ins, not the meshes: every level would draw at once. This carries each LOD
 * group's hidden state onto the meshes its stand-ins name, so a container draws LOD0 only, as for props.
 * `loadAssetContainer` applies it; exported for readers that load GLBs themselves.
 */
export function hideSkinnedStandIns(container: AssetContainer): void {
  const all: Node[] = [...container.transformNodes, ...container.meshes];
  for (const group of all) {
    // KHR_node_visibility (Babylon 9.26.2) sets TransformNode.isVisible = false, relying on inheritVisibility below it
    const hidden = (group as { isVisible?: boolean }).isVisible === false || !group.isEnabled(false);
    if (!LOD_GROUP.test(group.name) || !hidden) continue;
    for (const m of levelMeshes(all, group)) m.isVisible = false;
  }
}

/** The meshes of a LOD group: under it (props), or skinned meshes named by its stand-ins (characters). A multi-primitive
 * node becomes a TransformNode with `<name>_primitive<i>` mesh children, matched through their parent's name. */
function levelMeshes(all: readonly Node[], group: Node): Mesh[] {
  const under = meshesUnder(group);
  const names = new Set(group.getDescendants(false).map((n) => n.name));
  const named = all.filter((n): n is Mesh => n instanceof Mesh && n.getTotalVertices() > 0 && !under.includes(n) &&
    (names.has(n.name) || (n.parent !== null && names.has(n.parent.name) && !LOD_GROUP.test(n.parent.name))));
  return [...under, ...named];
}

/**
 * Pixels per metre at 1 m for the camera's vertical FOV and render height: an error of e metres at distance d covers
 * `e × factor / d` pixels. 1080 p at 60° ≈ 935.
 */
export function pixelsPerMetreAtOneMetre(verticalFovRad: number, renderHeightPx: number): number {
  return renderHeightPx / 2 / Math.tan(verticalFovRad / 2);
}

/** Distance at which level `k` may replace the previous one: its error covers at most `thresholdPx` pixels. */
export function lodSwitchDistances(
  lods: readonly { error_m: number }[],
  pixelsFactor: number,
  thresholdPx = 1,
): number[] {
  return lods.map((l) => (l.error_m * pixelsFactor) / thresholdPx);
}

/** One LOD level of a loaded asset: its meshes, error and the distance from which it may be drawn. */
export interface LodLevel {
  readonly node: string;
  readonly meshes: Mesh[];
  readonly errorM: number;
  readonly switchM: number;
}

export interface AppliedLods {
  /** Per level, LOD0 first. */
  readonly levels: readonly LodLevel[];
}

type NodeRoot = { getDescendants(directDescendantsOnly?: boolean): Node[] } | AssetContainer;

/**
 * The LOD levels of a loaded curated asset, each as its own meshes, WITHOUT wiring anything: for consumers that pick
 * the level per instance themselves (thin instances, where Babylon's per-mesh LOD would switch a whole group at once).
 * Instance level k's mesh at distance d when `lodIndex(levels, d)` returns k. The level meshes keep their
 * `KHR_node_visibility` state (levels > 0 hidden): show a level's meshes when you draw instances on them.
 * Empty for assets without `render.lods`.
 */
export function lodLevels(root: NodeRoot, descriptor: Descriptor, pixelsFactor = 935, thresholdPx = 1): LodLevel[] {
  const lods = (descriptor.render.lods ?? []).filter((l) => l.kind !== 'impostor'); // the impostor: createImpostor
  if (lods.length === 0) return [];
  const all: Node[] = 'rootNodes' in root ? root.rootNodes.flatMap((n) => [n, ...n.getDescendants(false)]) : root.getDescendants(false);
  const distances = lodSwitchDistances(lods, pixelsFactor, thresholdPx);
  return lods.map((l, k) => {
    const node = all.find((n) => n.name === l.node);
    return { node: l.node ?? '', meshes: node ? levelMeshes(all, node) : [], errorM: l.error_m, switchM: distances[k]! };
  });
}

/** The level to draw at `distanceM`: the last whose switch distance is ≤ the distance (0 when none). */
export function lodIndex(levels: readonly { switchM: number }[], distanceM: number): number {
  let k = 0;
  for (let i = 1; i < levels.length; i++) {
    if (levels[i]!.switchM <= distanceM) k = i;
  }
  return k;
}

/**
 * Wires a curated asset's LOD levels with Babylon's per-mesh LOD (`addLODLevel`), so the engine picks the level by
 * camera distance; instances made later from LOD0 follow it. Per MESH: for thin instances use `lodLevels` + `lodIndex`
 * instead. `root` = what holds the asset's nodes (an `AssetContainer` added to the scene, or an
 * `instantiateModelsToScene` result's root). Assets without `render.lods` are left untouched. Levels are switched only
 * where every level has one mesh per LOD0 mesh (true for the published props: one primitive per level).
 */
export function applyLods(root: NodeRoot, descriptor: Descriptor, pixelsFactor = 935, thresholdPx = 1): AppliedLods {
  const levels = lodLevels(root, descriptor, pixelsFactor, thresholdPx);
  if (levels.length < 2) return { levels };
  const base = levels[0]!.meshes;
  for (const level of levels.slice(1)) {
    if (level.meshes.length !== base.length) continue; // no 1:1 pairing: leave this level hidden
    level.meshes.forEach((m, i) => {
      m.isVisible = true; // KHR_node_visibility hid it; as a LOD level it is drawn through LOD0 (_masterMesh)
      base[i]!.addLODLevel(level.switchM, m);
    });
  }
  return { levels };
}

function meshesUnder(node: Node): Mesh[] {
  const out: Mesh[] = [];
  for (const n of [node, ...node.getDescendants(false)]) {
    if (n instanceof Mesh && (n as AbstractMesh).getTotalVertices() > 0) out.push(n);
  }
  return out;
}

/**
 * Retargets the animation groups of an `animset` container onto a character's skeleton by joint NAME (ASSET_FORMAT
 * §5.2: joint order differs between files). Returns new groups targeting `characterRoot`'s descendants; channels whose
 * joint the character lacks are dropped.
 */
export function bindClipsByName(
  animset: AssetContainer,
  characterRoot: { getDescendants(directDescendantsOnly?: boolean): { name: string }[] },
  clipNames?: readonly string[],
): AnimationGroup[] {
  const byName = new Map<string, unknown>();
  for (const node of characterRoot.getDescendants(false)) {
    if (!byName.has(node.name)) byName.set(node.name, node);
  }
  const out: AnimationGroup[] = [];
  for (const group of animset.animationGroups) {
    if (clipNames && !clipNames.includes(group.name)) continue;
    const clone = group.clone(group.name, (target: { name: string }) => byName.get(target.name) ?? null);
    // Channels whose target the character lacks (an animset's own mannequin mesh, a joint missing on this character)
    // clone with a null target, which Babylon dereferences on start: drop them.
    const targeted = clone.targetedAnimations;
    for (let i = targeted.length - 1; i >= 0; i--) {
      if (!targeted[i]!.target) targeted.splice(i, 1);
    }
    out.push(clone);
  }
  return out;
}

export { createImpostor, enableAlphaToCoverage, type Impostor } from './impostor';

export { FlagsMaterialPlugin, applyFlagsShading } from './flags-material';
export { loadCharacterArrays, loadImpostorArray, characterLayer, textureTransformOf, srgbFormat, linearFormat, createTextureArray, createImpostorAtlases } from './arrays';
export type { CharacterArray, ArrayKey, ImpostorArray, LayeredArray, ImpostorAtlases } from './arrays';
