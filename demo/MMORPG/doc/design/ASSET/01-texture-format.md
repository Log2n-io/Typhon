# ASSET — texture format for KayKit (KTX2 vs PNG)

**Date:** 2026-11-06 · **Status:** Measured; recommendation for Loïc · **Owner:** `mmo-asset`
**Reproduce:** `python scripts/measure_textures.py --ktx <ktx.exe>` (KTX-Software 4.4.2) → `build/texture-measure.json`

## Question

KayKit ships one atlas per pack (147 distinct after deduplication, 11 MB of PNG). Publish them as PNG or KTX2 (ETC1S or
UASTC), and at which size?

## Method

Every atlas of catalogue 1 was encoded at full size, 512, 256 and 128 (longest side) as RGBA8 (what a PNG becomes on
the GPU), KTX2 ETC1S (`--qlevel 128`) and KTX2 UASTC (`--uastc-quality 2 --zstd 18`), all with full mip chains,
then decoded back. **Error is measured where the models sample the texture**: at the distinct vertex UVs of every
published GLB using that atlas (up to 65 536 points), bilinear on both images, max and mean absolute error per channel
(0–255). GPU bytes include mips: RGBA8 4 B/px, ETC1S → BC1 0.5 B/px (BC7 1 B/px with alpha), UASTC → BC7/ASTC 1 B/px.
146 of 147 atlases measured (`tools_bits_map_empty`: the decoder wrote a 4-bit PNG the script does not read).

## Results (sum over 146 atlases)

| Variant | Wire MB | GPU MB | Mean err (avg) | p95 of max err | Worst max err |
|---|---:|---:|---:|---:|---:|
| PNG as shipped (RGBA8 full) | 11.0 | **526** | 0 | 0 | 0 |
| ETC1S full | 3.9 | 86 | 1.06 | 55.9 | 97.8 |
| UASTC full | 15.3 | 132 | 0.08 | 5.3 | 11.4 |
| RGBA8 256 | 5.4 | 44 | 0.42 | 63.7 | 121.9 |
| UASTC 256 | 4.1 | 11 | 0.50 | 61.4 | 121.9 |

**Per-texture size policy** (each atlas at the smallest size whose worst error at the model UVs is ≤ 4/255):

| Codec | Wire MB | GPU MB | Sizes chosen (128/256/512/full) | Worst max err |
|---|---:|---:|---|---:|
| PNG (RGBA8) | 9.6 | 211 | 68 / 17 / 11 / 50 | 4.0 |
| **UASTC + zstd** | **11.3** | **53** | 68 / 16 / 12 / 50 | 11.4 (one atlas, already at full size) |
| ETC1S | 2.9 | 53 | 57 / 2 / 0 / 87 | 97.8 |

## Findings

1. **GPU memory is the cost, not the wire.** The atlases are flat gradients: PNG squeezes a 1024² into ~15 KB, but it
   lands as 5.6 MB of RGBA8 with mips. All 146 cost 526 MB on the GPU against 11 MB downloaded. The GLBs (171 MB)
   dwarf the texture bytes on the wire whatever the format.
2. **Half the "atlases" are not palettes.** 76 have real alpha. Faces, badges, foliage and placeholder grids carry
   detail. A blanket downscale breaks them (max error up to 122 at 256); a blanket full size wastes the palettes.
   68 atlases are exact enough at 128².
3. **ETC1S is out**: worst error 98 on the detailed atlases even at full size, and 8 on the forest palette (visible
   banding on gradients). **UASTC is near-lossless** (p95 max 5.3 at full size).
4. Even the forest palette (1 584 assets) cannot drop below full size under a strict per-vertex max: a few vertices
   sit on column borders, and a smaller image blends the neighbouring colour there (max 16.8 at 512, mean 0.16).

## Recommendation

**KTX2 UASTC + zstd, at a per-texture size chosen by this measurement (max error ≤ 4/255 at the model UVs).**
GPU memory **526 MB → 53 MB (−90 %)**, wire about the same as PNG (11.3 MB vs 11.0 MB), quality unchanged to the
eye. The size is chosen by the pipeline, recorded in the catalogue's `textures`, and re-measured whenever an atlas
changes. Babylon 9.26 already loads KTX2 (`KHR_texture_basisu`) in SWG; the transcoder is self-hosted, never from a
CDN (SWG `configureDecoders`).

Costs: a Basis transcoder in the client (WASM, loaded once), and on a GPU without BC7/ASTC the texture falls back to
RGBA8, so it costs what PNG costs there but is never wrong. Mip bleeding between palette columns at distance is
present in every variant and is a separate question (edge padding in curation, if it shows).

Applies from A2 (the curated pipeline); v0 stays PNG. **Decision (Loïc, 2026-11-06): GO**, with checks (a) and (b) below.

## Check (a): mip levels

`python scripts/measure_textures.py --ktx <ktx> --mips` → `build/texture-measure-mips.json`. Every mip level of the
policy variant (UASTC at its chosen size) and of the PNG path (RGBA8 full size, GPU-generated mips equivalent), error
against the **original level 0** at the model UVs: what an asset looks like at a distance versus its true colour.
Grouped by mip width, so the two paths compare at the same screen footprint (146 atlases):

| Mip width (px) | PNG path: mean / median p95 / 90th pct p95 | UASTC policy: mean / median p95 / 90th pct p95 |
|---:|---|---|
| 512 | 0.16 / 0.0 / 0.7 | 0.57 / 1.0 / 2.7 |
| 256 | 0.60 / 0.8 / 8.1 | 1.29 / 1.2 / 12.2 |
| 128 | 1.50 / 1.3 / 24.1 | 2.46 / 1.7 / 26.4 |
| 64 | 3.18 / 2.5 / 49.9 | 3.36 / 3.3 / 48.9 |
| 32 | 6.55 / 9.9 / 63.6 | 7.02 / 9.8 / 69.2 |
| 16 | 13.5 / 27.2 / 85.9 | 14.7 / 27.7 / 93.0 |
| 8 | 25.2 / 56.7 / 109 | 26.7 / 57.6 / 115 |

- **The drift is mipmapping, not the codec**: at equal footprint UASTC adds 0.2–1.5 to the mean. Below ~64 px wide
  the palette blocks blend into their neighbours (forest atlas: p95 3.8 at 64 px, 12.7 at 32, 36.9 at 16): distant
  trees turn muddy whatever the format.
- Block-aware edge padding cannot fix it: by 32 px a 128-px palette column is 4 texels wide, its neighbours are inside
  every filter footprint. Padding only helps the first 2–3 levels, where the error is already small.
- **Cap per texture class, never globally** (`--classes`, `build/texture-classes.json`). A first test (share of faces
  sampling one flat colour) misreads KayKit: its cells are vertical gradients, so only 38 % of forest faces are flat
  although every face sits inside one cell. The class is taken instead from the measured error at the 64 px level at
  the texture's model UVs: **palette** if its p95 ≤ 4/255 there. Result: **39 palette atlases** (forest among them,
  2 280 of 4 556 asset-texture uses), **107 detailed** (dungeon 4.2, hex 9.9, characters, badges, foliage): those
  keep their full chain.
- **How the cap ships:** never a truncated chain. Babylon 9.26.2 sets `TEXTURE_MAX_LEVEL` only on cube textures
  (`engine.cubeTexture.pure.js`); the KTX2 2D path (`khronosTextureContainer2.js` `_createTexture`) uploads the levels
  it gets and sets nothing, so a chain stopping at 64 px is incomplete in WebGL2 and samples black. The published KTX2
  keeps its **full chain** (safe for any reader); the catalogue's texture entry carries `max_lod` (palette class
  only) and the reader's Babylon helper clamps `TEXTURE_MAX_LOD` on it after load. A reader that ignores it shows the
  muddy distant colour, never black.
- **Still to do before A2 publishes:** the side-by-side at distance **in motion** (camera pan), capped vs uncapped, on
  the palette class.

## Check (b): Babylon 9.26.2 paths and cost

Decision tree for UASTC (read from the shipped `babylon.ktx2Decoder.js` 9.26.2), first match wins:
`forceRGBA` → RGBA32 · `astc` cap → ASTC 4×4 (mobile) · `bptc` cap → **BC7** (desktop) ·
`useRGBAIfASTCBC7NotAvailableWhenUASTC` → RGBA32 · `etc2` → ETC2 (ETC1 if opaque) · `etc1` → ETC1 · `s3tc` → BC3/BC1 ·
`pvrtc` (power of two only) → PVRTC · else RGBA32.

- Without BC7/ASTC the **default** falls to ETC2/BC1/BC3: still compressed (0.5–1 B/px) but lower quality, and
  through `msc_basis_transcoder.wasm` (456 KB extra download). With `useRGBAIfASTCBC7NotAvailableWhenUASTC` it
  becomes RGBA32: PNG's GPU cost and quality, no extra wasm. Recommended: set the option (quality first; such GPUs are
  rare: desktop WebGL2 exposes BC7, mobile ASTC).
- **Decision: set `useRGBAIfASTCBC7NotAvailableWhenUASTC`** (mmo-main, 2026-11-06).
- **The forced-RGBA "1 × 1" is a Babylon metadata bug, the data is right.** Level 0 read back at its real size
  (`engine._readTexturePixels(it, 256, 256, -1, 0)`) has the same mean RGB as the source PNG (146 / 133 / 125 both).
  Cause, `khronosTextureContainer2.js` `_createTexture`, uncompressed branch: `internalTexture.width/height` are
  overwritten with each mip's size before its upload and never restored, so they end at the last level (1 × 1).
  Anything reading them on an RGBA KTX2 (`getSize()`, texel-size uniforms, memory accounting) is wrong; rendering is
  not. Minimal repro: load any mipmapped KTX2 with `KhronosTextureContainer2.DefaultDecoderOptions.forceRGBA = true`
  and read `texture.getInternalTexture().width` (expected the level-0 width, got 1). Fix: restore level-0 size after
  the loop. Filed upstream: https://github.com/BabylonJS/Babylon.js/issues/19124 (still on master, 2026-11-06).

Measured in Chromium (Playwright) on Loïc's machine, localhost (no network), trial page `viewer/ktx2-trial.html` over
the 146 atlases at the policy sizes (11.3 MB):

| | Result |
|---|---|
| Caps | bptc ✔, s3tc ✔, astc ✗, etc2 ✗ → **BC7** chosen for all 146 (engine format 36492) |
| Decoder download (BC7 path) | `babylon.ktx2Decoder.js` 24 KB + `uastc_bc7.wasm` 15 KB + `zstddec.wasm` 29 KB = **68 KB**, self-hosted (SWG `configureDecoders`), never the CDN |
| First texture (worker + wasm init + transcode) | 26 ms |
| The other 145, in parallel | **185 ms** wall |
| Same atlases as PNG (decode + upload) | 718 ms wall |

KTX2 loads the full set ~4× faster than PNG here: UASTC→BC7 is a block-to-block transcode in workers, while PNG pays
an image decode and a full RGBA upload with GPU mip generation on the main thread.
