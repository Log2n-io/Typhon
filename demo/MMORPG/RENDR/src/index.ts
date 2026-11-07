/**
 * @mmorpg/rendr — render core (README). Today: the static multi-draw core (one WEBGL_multi_draw call per class material
 * and pass, instance data in textures), the shader chunks material plugins include, and a ready static-instance plugin.
 */
export { MAX_DRAWS, packBatch, type FrameView, type PackBatch, type PackCursor, type PackRange, type PackTargets } from './pack';
export {
  DEFAULT_SLOTS_PER_ROW,
  IDX_TEXELS_PER_ROW,
  MD_SAMPLERS,
  MD_VERTEX_DEFINITIONS,
  MD_VERTEX_MAIN_BEGIN,
  bindMultiDraw,
  isMultiDrawMesh,
  multiDrawDefines,
  multiDrawTextures,
  slotsPerRow,
  withDrawIdExtension,
  type InstanceLayout,
  type MultiDrawTextures,
} from './shader';
export {
  MultiDraw,
  instanceParts,
  multiDrawSupported,
  patchCreateEffect,
  type DrawSource,
  type DrawTemplate,
  type MultiDrawOptions,
  type Part,
} from './multidraw';
export { STATIC_LAYOUT, StaticInstancePlugin, TINT_WHITE, packTint, writeStatic, writeStaticYaw, type StaticPluginOptions } from './static-plugin';
