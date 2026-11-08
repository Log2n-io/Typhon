// Process-wide render switches (A/B diagnostics for perf windows), read when shaders are built. The editor sets them from its
// URL (?skyfog=0, ?ao=0) BEFORE creating a world view; the package never reads the URL or the DOM (CLINT R5). They are not
// per-instance: two views in one page share them.

export const terraFlags = {
  /** Sky dome + sky-coloured fog on every Standard/PBR material; false keeps Babylon's flat fog and no dome. */
  skyFog: true,
  /** Baked terrain light (AO, horizon, contacts) in the patch shader. */
  terrainLight: true,
};
