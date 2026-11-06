# ASSET — characters, weapons, clips (A4), proposal

**Date:** 2026-11-06 · **Status:** Proposal to `mmo-main` / `mmo-avatr` before building · **Owner:** `mmo-asset`
**Answers:** `doc/design/AVATR/README.md` §8 (and §2, §3, §6). Order of delivery: character LODs first (Loïc), then
region masks, part slots, sockets, weapon descriptors, clip metadata.

## 1. Character LODs (first)

**Measured** (gltfpack 1.3 on the 64 characters, `build/charlod/batch.json`; visual check on the Knight in
`viewer/lod-trial.html?mode=knight`):

| Method | Knight (5 800) | All 64: median (min–max) | Look |
|---|---:|---|---|
| Whole-body simplification, E 0.05 | 1 605 | — | silhouette and armour kept, eyes lost |
| Whole-body, E 0.2 permissive | 778 | — | **arms and legs gone**: the error is relative to the whole body, small parts vanish first |
| Whole-body, aggressive (`-sa`) | 467 | — | broken: holes in the face, spikes |
| **Per part, E 0.05** (each part's error relative to its own size), then merged | 2 036 | **2 194 (1 045–8 008)** | every limb kept |
| **Per part, E 0.15 permissive**, then merged | 1 382 | **1 358 (401–4 172)** | every limb kept, blockier |

Skins survive every level (23 joints; Mannequin_Medium 21), so clips bind unchanged.

**Proposal:**
- `lod0` = the parts as authored (separate meshes: part swaps, the hero path).
- `lod1` = **parts merged into one mesh**, per-part simplification E 0.05 (~2.2 k median): the near crowd.
- `lod2` = merged, per-part E 0.15 (~1.4 k median): the far crowd.
- Same GLB, sibling nodes, `KHR_node_visibility`, `render.lods` with `triangles` and `error_m`, exactly as props (§5.1).
- AVATR's ~400-triangle target is **not reachable by automatic simplification without losing limbs** on most
  characters (only the simplest reach 400–700). Below ~7 px (SWG's sprite band) an **animated impostor** or the VAT tier
  covers it; a hand-built or scripted low-poly proxy per character is the alternative (cost: Blender builder work per
  character). Not proposed now: measure AVATR's crowd at 2.2 k / 1.4 k first.

## 2. Region masks

Per character, the atlas split into **uniform-colour cells** (KayKit atlases are grids of vertical gradients), each cell
labelled with a region: `skin`, `hair`, `shirt`, `pants`, `accent`, `metal`, `fixed`.

- ASSET segments each character's atlas into cells automatically (rectangles of one gradient).
- **AVATR's lab labels them** (a human or a heuristic per character) and hands the labels to ASSET as a curation input
  (`curation/regions.json`), like the clips: one labelling tool (AVATR), one publisher (ASSET), validated (every cell of
  every used UV labelled).
- Published as a cell table in the descriptor: `regions: {atlas, cells: [{rect: [u0, v0, u1, v1], region}]}` (small,
  readable by the shader setup, no extra texture). An R8 mask texture can be derived from it later if the shader wants one.

## 3. Part slots

`parts: [{node, slot, replaces?: [slot]}]` on characters, from node-name rules (`curation/characters.json`):
`*_ArmLeft` → `arm.l`, `*_Head` → `head`, `*_Helmet|_Hat|_Hood|_Crown|_Headband` → `headwear`, `*_Cape|_Cloak|_Backpack|
_Quiver|_Wings` → `back`, `*_Eyes|_Jaw` → `extra`… Slot vocabulary as AVATR §8: `body`, `head`, `arm.l`, `arm.r`,
`leg.l`, `leg.r`, `headwear`, `face`, `back`, `shoulder.l`, `shoulder.r`, `waist`, `tail`, `extra`.
`replaces` is derived: a character with headwear and **no head node** (e.g. `paladin_with_helmet`) gets
`replaces: [head]`. Unmatched nodes are reported, never guessed (`extra` only by explicit rule).

## 4. Sockets (per rig, overridable per character)

`sockets: [{name, joint, pos, rot}]`, joint frame, metres: `hand.r` / `hand.l` = the `handslot` joints, identity;
`back`, `hip.l`, `hip.r`, `head_top`, `chest`, `feet` as offsets from `chest` / `hips` / `head` / `root`, measured on
each rig's Mannequin bind pose (bounds of the matching parts); `overhead` from the character's bounds. Per-character
overrides where a character's shape needs it (big helmets, capes).

## 5. Weapons and shields

Same choice as tiles: weapons stay `kind: prop` (no reader skips them) with a **`weapon` block**:
`{hand: main|off|both, family: 1h|2h|dual|bow|crossbow|rifle|staff|wand|shield|unarmed|tool, grip: {pos, rot},
grip_secondary?: {pos, rot}, tip?: {pos, rot}, sheath: socket name, for_rig: medium|large}`.
Family and hand by name rules (`curation/weapons.json`) over adv, weapons, skeletons and the Mystery Monthly props;
`grip` identity first (KayKit authors weapons around the handslot), verified by AVATR M1 and corrected per weapon;
`*_large` variants → `for_rig: large`.

## 6. Clip metadata

AVATR's analyser output (`clips.json`) becomes `curation/clips.json`; ASSET validates it (every clip exists in its
animset, values in range, contacts within the clip) and publishes `animset.clips[]`:
`{name, duration_s, channels, category, loop, pose, natural_speed_mps, contacts: {l, r}: [[t0, t1]], events: [{t, kind}],
upper_ok, additive_ok, displacement?, excluded}`. Categories as AVATR §8.

Also: the animset GLBs drop KayKit's mannequin mesh (bytes only; clips unchanged).

## 7. Delivery

One format revision per landed piece, each announced: (1) character LODs, (2) part slots + sockets, (3) weapons,
(4) regions (needs AVATR's labels), (5) clips (needs AVATR's `clips.json`).

## Open for confirmation

1. LOD levels: lod0 parts / lod1 merged ~2.2 k / lod2 merged ~1.4 k; no automatic ~400 level (impostor/VAT/proxy later).
2. Regions labelled by AVATR's lab, published by ASSET as a cell table.
3. `weapon` block on props rather than a `weapon` kind.
