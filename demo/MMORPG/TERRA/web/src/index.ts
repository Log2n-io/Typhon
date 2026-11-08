// @mmorpg/terra: TERRA's runtime surface for the game client (CLINT) and other modules. The editor (main.ts, editor/,
// perf/, dev/, the fly camera) is not part of it.

export { TerraWorldView, type WorldViewOptions, type WorldViewStats } from './view/world-view';
export {
  bundleChunkUrl, checkManifest, devBundleBase, type FetchBytes, KNOWN_MANIFEST_SCHEMA, loadManifest,
  type ParamValue, type SurfaceInfo, type WorldManifest, type WorldParams,
} from './bundle/manifest';
export { CHUNK_MAGIC, CHUNK_SCHEMA, type ChunkData, decodeChunk, getBit, type PropInstance } from './bundle/chunk-codec';
export { sampleGround } from './stream/streamer';
export { terraFlags } from './render/flags';
