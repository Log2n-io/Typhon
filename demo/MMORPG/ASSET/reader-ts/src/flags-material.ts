/**
 * Reference shading of the merged character levels' per-vertex `_FLAGS` (ASSET_FORMAT §6, revision 11) on Babylon's
 * PBRMaterial, as a material plugin: R emissive (the vertex's albedo glows), G metallic (replaces the material's),
 * A opacity (dithered screen-door transparency inside the one opaque draw, 08-characters.md §1.1). B (layer) is the
 * consumer's. Active only on meshes carrying the `flags` vertex buffer (loaded by the reader's loader extension), so
 * lod0 keeps its authored materials. Used by the asset viewer; a consumer may copy or replace it.
 */
import { MaterialDefines } from '@babylonjs/core/Materials/materialDefines';
import { MaterialPluginBase } from '@babylonjs/core/Materials/materialPluginBase';
import type { Material } from '@babylonjs/core/Materials/material';
import type { AbstractMesh } from '@babylonjs/core/Meshes/abstractMesh';
import type { Scene } from '@babylonjs/core/scene';
import { RegisterClass } from '@babylonjs/core/Misc/typeStore';
import { FLAGS_KIND } from './babylon';

class FlagsDefines extends MaterialDefines {
  MMORPG_FLAGS = false;
}

export class FlagsMaterialPlugin extends MaterialPluginBase {
  constructor(material: Material) {
    super(material, 'MmorpgFlags', 200, { MMORPG_FLAGS: false });
    this._enable(true);
  }

  override prepareDefines(defines: MaterialDefines, _scene: Scene, mesh: AbstractMesh): void {
    (defines as unknown as FlagsDefines).MMORPG_FLAGS = mesh.isVerticesDataPresent(FLAGS_KIND);
  }

  override getAttributes(attributes: string[], _scene: Scene, mesh: AbstractMesh): void {
    if (mesh.isVerticesDataPresent(FLAGS_KIND)) attributes.push(FLAGS_KIND);
  }

  override getClassName(): string {
    return 'FlagsMaterialPlugin';
  }

  override getCustomCode(shaderType: string): { [pointName: string]: string } | null {
    if (shaderType === 'vertex') {
      return {
        CUSTOM_VERTEX_DEFINITIONS: '#ifdef MMORPG_FLAGS\nattribute vec4 flags;\nvarying vec4 vFlags;\n#endif',
        CUSTOM_VERTEX_MAIN_END: '#ifdef MMORPG_FLAGS\nvFlags = flags;\n#endif',
      };
    }
    return {
      CUSTOM_FRAGMENT_DEFINITIONS: '#ifdef MMORPG_FLAGS\nvarying vec4 vFlags;\n#endif',
      // A: ordered-dither discard (4x4 Bayer) keeps one opaque draw for the glass/visor parts
      CUSTOM_FRAGMENT_MAIN_BEGIN: `#ifdef MMORPG_FLAGS
if (vFlags.a < 0.999) {
  ivec2 p = ivec2(mod(gl_FragCoord.xy, 4.0));
  int i = p.x + 4 * p.y;
  float bayer[16] = float[16](0.0, 8.0, 2.0, 10.0, 12.0, 4.0, 14.0, 6.0, 3.0, 11.0, 1.0, 9.0, 15.0, 7.0, 13.0, 5.0);
  if ((bayer[i] + 0.5) / 16.0 >= vFlags.a) discard;
}
#endif`,
      // G: metallic per vertex (the merged material's own factor is the textured source material's)
      '!vec2 metallicRoughness=surfaceReflectivityColor\.rg;':
        'vec2 metallicRoughness=surfaceReflectivityColor.rg;\n#ifdef MMORPG_FLAGS\nmetallicRoughness.r=vFlags.g;\n#endif',
      // R: emissive parts glow with their (painted) albedo
      '!vec3 finalEmissive=vEmissiveColor;': 'vec3 finalEmissive=vEmissiveColor;\n#ifdef MMORPG_FLAGS\nfinalEmissive+=surfaceAlbedo*vFlags.r;\n#endif',
    };
  }
}

/** Attaches the plugin to every material of the meshes that carry `flags` (idempotent). */
export function applyFlagsShading(meshes: readonly AbstractMesh[]): void {
  for (const m of meshes) {
    const mat = m.material;
    if (!mat || !m.isVerticesDataPresent(FLAGS_KIND)) continue;
    if (!mat.pluginManager?.getPlugin('MmorpgFlags')) new FlagsMaterialPlugin(mat);
  }
}

// Material.clone()/serialize() re-create plugins by class name: without this, clone() throws "FlagsMaterialPlugin not found"
RegisterClass('BABYLON.FlagsMaterialPlugin', FlagsMaterialPlugin);
