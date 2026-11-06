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
import type { AssetCatalogue, Descriptor } from './catalogue';

/** glTF animations do not start on load: the caller decides what plays. */
const LOAD_OPTIONS = { pluginOptions: { gltf: { animationStartMode: 0 /* NONE */ } } } as const;

export class LeftHandedSceneError extends Error {
  override readonly name = 'LeftHandedSceneError';
}

let decodersRoot: string | null = null;

/**
 * Points Babylon's run-time decoders at a self-hosted copy (pinned to this Babylon version). Absolute URL: the KTX2
 * decoder runs in workers created from blob: URLs, against which a relative URL resolves to nothing.
 */
export function configureDecoders(baseUrl: string): void {
  const root = new URL(baseUrl.endsWith('/') ? baseUrl : `${baseUrl}/`, globalThis.location?.href).href;
  const ktx = `${root}ktx2Transcoders/1/`;
  MeshoptCompression.Configuration = { decoder: { url: `${root}meshopt_decoder.js` } };
  KhronosTextureContainer2.URLConfig = {
    jsDecoderModule: `${root}babylon.ktx2Decoder.js`,
    wasmUASTCToASTC: `${ktx}uastc_astc.wasm`,
    wasmUASTCToBC7: `${ktx}uastc_bc7.wasm`,
    wasmUASTCToRGBA_UNORM: `${ktx}uastc_rgba8_unorm_v2.wasm`,
    wasmUASTCToRGBA_SRGB: `${ktx}uastc_rgba8_srgb_v2.wasm`,
    wasmUASTCToR8_UNORM: `${ktx}uastc_r8_unorm.wasm`,
    wasmUASTCToRG8_UNORM: `${ktx}uastc_rg8_unorm.wasm`,
    jsMSCTranscoder: `${ktx}msc_basis_transcoder.js`,
    wasmMSCTranscoder: `${ktx}msc_basis_transcoder.wasm`,
    wasmZSTDDecoder: `${root}zstddec.wasm`,
  };
  // Without BC7/ASTC, RGBA32 (PNG's cost and quality) rather than ETC/BC1 through a 456 KB transcoder (01-texture-format).
  KhronosTextureContainer2.DefaultDecoderOptions.useRGBAIfASTCBC7NotAvailableWhenUASTC = true;
  decodersRoot = root;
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
  if (decodersRoot === null) {
    configureDecoders(catalogueDecodersUrl(catalogue));
  }
  return LoadAssetContainerAsync(catalogue.glbUrl(id), scene, LOAD_OPTIONS);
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
    return { node: l.node ?? '', meshes: node ? meshesUnder(node) : [], errorM: l.error_m, switchM: distances[k]! };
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

export { createImpostor, type Impostor } from './impostor';
