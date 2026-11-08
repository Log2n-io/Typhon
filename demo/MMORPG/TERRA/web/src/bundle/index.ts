// @mmorpg/terra/bundle: the pure bundle code (chunk decoding, manifest and URL layout). No Babylon, no DOM: cheap to import
// from tests and from MOTOR's sources (CLINT R7 ask, 2026-11-08).

export {
  bundleChunkUrl, checkManifest, devBundleBase, type FetchBytes, KNOWN_MANIFEST_SCHEMA, loadManifest,
  type ParamValue, type SurfaceInfo, type WorldManifest, type WorldParams,
} from './manifest';
export { CHUNK_MAGIC, CHUNK_SCHEMA, type ChunkData, decodeChunk, getBit, type PropInstance } from './chunk-codec';
