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

Recipe (gltfpack 1.3, two passes per level): (1) `-noq -tr -kn -si R -se E [-sp]` keeps nodes, so each part is
simplified against its own size; (2) `-noq -tr` without `-kn` merges the parts sharing material and skin into one mesh.
Measured with R/E = 0.25/0.05 (lod1) and 0.07/0.15 `-sp` (lod2).

**Inverse bind matrices (AVATR requirement d), measured on the Knight:** gltfpack's default position quantization
rewrites **all 23 IBMs** (it bakes the dequantization into them, e.g. `root` scale 1.0 → 0.00016), so a shared
canonical rig would break. `-noq` and **`-vpf`** (float positions; normals and UVs still quantized) keep every IBM
bit-identical. Characters therefore use `-vpf`, and the publish checks IBM equality per joint name against the source.

**Survey of the 64 characters** (catalogue 14): 1 skin each; textures are **embedded** in the GLBs (not published as
files: requirement e needs them extracted to KTX2); **20 characters have 2-3 materials** (19 × 2, `marksman` × 3:
requirement c needs their atlases merged or the character flagged); **14 carry an unskinned primitive** (POSITION,
NORMAL, TEXCOORD_0 only): 23 rigid parts (hats, helmets, capes, wings, jetpack) parented under the `head` or `chest`
joint (Space Ranger nests 3 under other parts); requirement b needs JOINTS_0/WEIGHTS_0 added, weight 1 on the
nearest joint ancestor, node transforms baked into the bind pose).

**Proposal:**
- `lod0` = the parts as authored (separate meshes: part swaps, the hero path).
- `lod1` = **parts merged into one mesh**, per-part simplification E 0.05 (~2.2 k median): the near crowd.
- `lod2` = merged, per-part E 0.15 (~1.4 k median): the far crowd.
- Same GLB, sibling nodes, `KHR_node_visibility`, `render.lods` with `triangles` and `error_m`, exactly as props (§5.1).
- AVATR's ~400-triangle target is **not reachable by automatic simplification without losing limbs** on most
  characters (only the simplest reach 400–700). Below ~7 px (SWG's sprite band) an **animated impostor** or the VAT tier
  covers it; a hand-built or scripted low-poly proxy per character is the alternative (cost: Blender builder work per
  character). Not proposed now: measure AVATR's crowd at 2.2 k / 1.4 k first.

## 1.1 Multi-material characters: merged (D21, AVATR c; mmo-main 2026-11-06: merge, never flag)

The 20 characters with 2-3 materials, by what the merge has to do (texture sizes measured on the embedded PNGs):

| Case | Characters | Textures | Merged atlas |
|---|---|---|---|
| **Same texture, other material properties** (metallic, emissive glow, transparent visor) | `paladin`, `paladin_with_helmet` (metallic); `robot_one`, `robot_two`, `4gtn`, `4gtn_forgotten` (glow); `spaceranger_flightmode` (transparent) | one 1024² | **1024²**, unchanged |
| **Second material untextured** (constant colour) | `clanker`, `necromancer`, `skeleton_golem`, `skeleton_mage`, `skeleton_minion`, `skeleton_rogue`, `skeleton_warrior` (`Glow`, emissive); `protagonist_a`, `witch`, `cleric`, `lorekeeper` (`glass`, white, alpha 0.2) | one 1024² | **1024²**: the constant colour goes into one reserved cell |
| **Two or three textures** | `actionfigure` (body 1024² + faces 1024²) | 2 × 1024² | **1024², nothing halved**: the face sheet's used region (~400 × 384 px) is packed into the body atlas's free 712 × 624 px area |
| | `marksman` (body 1024² + ghillie foliage 1024 × 336 + face net 512²) | 1.61 Mpx | **1024²**: the body uses the top half only; foliage's used rows (1024 × 256) packed full-size into the bottom half; the face net (512 × 496 used) is the only texture halved (256 × 248, error measured before publishing) |

- 18 of 20 keep their 1024² atlas; the merge is about **material properties**, not texels. One material means the
  per-part properties (metallic, emissive, transparent/glass) move to **per-vertex flags in `COLOR_0`**
  (requirement b already asks for a consistent `COLOR_0`): R = emissive, G = metallic, A = opacity. Glass and visor
  (alpha 0.2) cannot blend inside one opaque draw: they become **dithered (screen-door) transparency** in the crowd
  LODs; lod0 (parts, hero path) keeps the authored materials.
- **Common texture size (requirement e)**: 68 of 73 character textures are 1024²; the two Mannequins (512²) and
  `frostgolem` (256²) are upscaled to 1024² (gradient palettes, no visible loss). `actionfigure` and `marksman` fit
  the 1024² layer only by downscaling their extra textures; this is measured (texel error per region) before publishing.
  The alternative, a 2048² array layer, would force all 64 layers to 2048² (4× memory): rejected.
- **Reserved cell** for the untextured materials: 16 × 16 px at (1008, 1008), bottom-right, in the 6 textures that need
  one. No UV of any character using that texture touches it (union over all users: `skeleton_texture_A` serves 6
  skeletons); on `skeleton_texture_A` its texels are already uniform, so AVATR's stopgap mask on `skeleton_warrior`
  stays valid. The publish checks the cell stays outside every UV footprint, with a margin against mip bleed.
- Packing was chosen over halving by measured UV coverage: body atlases use 6-10 % of their cells (palette grids).
- **Compression (AVATR condition)**: layers ship KTX2 UASTC (D14), transcoded to BC7 / ASTC 4×4 (8 bpp): ~1.4 MB per
  1024² layer with mips, ~90 MB for 64 layers (RGBA8 would be ~350 MB).
- **Two texture-array classes, sized by measurement (D14 method, mmo-main 2026-11-06)**: every character texture
  encoded KTX2 UASTC at full / 512 / 256, worst error at the model UVs (level 0, ≤ 8 192 UV points per texture;
  raw: `ASSET/build/char512/result.json`). Limit ≤ 4/255.
  - 48 distinct textures, **34 pass at 512²** (most 1.2-3.4); 14 fail (worst first): `driver` 51.5, marksman foliage
    42.0, `spaceranger` 36.8, `animatronic` 35.4, `robot` 32.9, `paladin` 28.3, `protagonist` 28.3, `cleric` 11.6,
    actionfigure faces 9.9, `marksman` 9.5, `barbarian` 9.1, `magical_girl` 8.9, `hoarder` 6.9, `superhero` 5.9
    (fine detail: faces, decals, text).
  - After the merges (actionfigure and marksman become one atlas each): **45 layers = 32 in a 512² array + 13 in a
    1024² array**; **44 characters at 512², 19 at 1024²**. Memory, UASTC → BC7/ASTC with mips: **11.2 + 18.2 = 29 MB**
    against 63 MB for 45 layers at 1024² (D23: the 34 MB matter on low-end GPUs). Cost: one extra texture bind per
    pass, not per character.
  - **marksman's face net** halved for packing measures 24/255: it fails, so marksman cannot be packed loss-free into
    one 1024² layer (open, see below).
- Region cells (§2) are segmented on the **merged, published** atlases, after this step.

## 1.2 D19 applied to characters (proposal; Loïc confirms, ambiguous ones are his call)

Classified by name, props and textures (not a render review): **32 medieval-fantasy, 2 rig, 13 ambiguous, 10 modern,
7 sci-fi**. Modern and sci-fi go on the D19 denylist (raw index only, never curated), like the excluded packs.

| Character | Pack / drop | Class | Note |
|---|---|---|---|
| `kk.adv.engineer` | Adventurers | ambiguous | wrench, shotgun, turret: steampunk/modern kit |
| `kk.mm4.monster` | Mystery Monthly drop 4 | ambiguous | generic horror creature |
| `kk.mm4.ninja` | Mystery Monthly drop 4 | ambiguous | feudal Japan: historical, not European medieval |
| `kk.mm4.werewolf_man` | Mystery Monthly drop 4 | ambiguous | modern clothes before the turn |
| `kk.mm5.caveman` | Mystery Monthly drop 5 | ambiguous | prehistoric |
| `kk.mm5.clanker` | Mystery Monthly drop 5 | ambiguous | mechanical construct: could pass as a golem |
| `kk.mm5.helper_a` | Mystery Monthly drop 5 | ambiguous | toy-workshop elf (holiday) |
| `kk.mm5.helper_b` | Mystery Monthly drop 5 | ambiguous | toy-workshop elf (holiday) |
| `kk.mm5.protagonist_a` | Mystery Monthly drop 5 | ambiguous | casual adventurer with glasses |
| `kk.mm5.protagonist_b` | Mystery Monthly drop 5 | ambiguous | casual adventurer |
| `kk.mm6.hoarder` | Mystery Monthly drop 6 | ambiguous | scavenger with backpack |
| `kk.mm6.magicalgirl` | Mystery Monthly drop 6 | ambiguous | anime magical girl |
| `kk.mm6.toysoldier` | Mystery Monthly drop 6 | ambiguous | toy soldier: rifle, trumpet |
| `kk.adv.barbarian` | Adventurers | medieval-fantasy |  |
| `kk.adv.barbarian_large` | Adventurers | medieval-fantasy |  |
| `kk.adv.druid` | Adventurers | medieval-fantasy |  |
| `kk.adv.knight` | Adventurers | medieval-fantasy |  |
| `kk.adv.mage` | Adventurers | medieval-fantasy |  |
| `kk.adv.ranger` | Adventurers | medieval-fantasy |  |
| `kk.adv.rogue` | Adventurers | medieval-fantasy |  |
| `kk.adv.rogue_hooded` | Adventurers | medieval-fantasy |  |
| `kk.mm4.orcraider` | Mystery Monthly drop 4 | medieval-fantasy |  |
| `kk.mm4.paladin` | Mystery Monthly drop 4 | medieval-fantasy |  |
| `kk.mm4.paladin_with_helmet` | Mystery Monthly drop 4 | medieval-fantasy |  |
| `kk.mm4.werewolf_wolf` | Mystery Monthly drop 4 | medieval-fantasy |  |
| `kk.mm5.blackknight` | Mystery Monthly drop 5 | medieval-fantasy |  |
| `kk.mm5.frostgolem` | Mystery Monthly drop 5 | medieval-fantasy |  |
| `kk.mm5.tiefling` | Mystery Monthly drop 5 | medieval-fantasy |  |
| `kk.mm5.vampire` | Mystery Monthly drop 5 | medieval-fantasy |  |
| `kk.mm5.witch` | Mystery Monthly drop 5 | medieval-fantasy |  |
| `kk.mm6.avianswordsman` | Mystery Monthly drop 6 | medieval-fantasy |  |
| `kk.mm6.cleric` | Mystery Monthly drop 6 | medieval-fantasy |  |
| `kk.mm6.farmer_a` | Mystery Monthly drop 6 | medieval-fantasy |  |
| `kk.mm6.farmer_b` | Mystery Monthly drop 6 | medieval-fantasy |  |
| `kk.mm6.lorekeeper` | Mystery Monthly drop 6 | medieval-fantasy |  |
| `kk.mm6.monstrosity` | Mystery Monthly drop 6 | medieval-fantasy |  |
| `kk.mm6.orcbrute` | Mystery Monthly drop 6 | medieval-fantasy |  |
| `kk.mm6.plantwarrior` | Mystery Monthly drop 6 | medieval-fantasy |  |
| `kk.proto.dummy` | Prototype Bits | medieval-fantasy | training dummy |
| `kk.skeletons.necromancer` | Skeletons | medieval-fantasy |  |
| `kk.skeletons.skeleton_golem` | Skeletons | medieval-fantasy |  |
| `kk.skeletons.skeleton_mage` | Skeletons | medieval-fantasy |  |
| `kk.skeletons.skeleton_minion` | Skeletons | medieval-fantasy |  |
| `kk.skeletons.skeleton_rogue` | Skeletons | medieval-fantasy |  |
| `kk.skeletons.skeleton_warrior` | Skeletons | medieval-fantasy |  |
| `kk.mm4.actionfigure` | Mystery Monthly drop 4 | modern |  |
| `kk.mm4.animatronic_creepy` | Mystery Monthly drop 4 | modern |  |
| `kk.mm4.animatronic_normal` | Mystery Monthly drop 4 | modern |  |
| `kk.mm4.clown` | Mystery Monthly drop 4 | modern |  |
| `kk.mm4.driver` | Mystery Monthly drop 4 | modern |  |
| `kk.mm4.monstercostume` | Mystery Monthly drop 4 | modern |  |
| `kk.mm4.survivalist` | Mystery Monthly drop 4 | modern |  |
| `kk.mm5.hiker` | Mystery Monthly drop 5 | modern |  |
| `kk.mm5.superhero` | Mystery Monthly drop 5 | modern |  |
| `kk.mm6.marksman` | Mystery Monthly drop 6 | modern | ghillie suit, sniper rifle |
| `kk.anim.mannequin_large` | Character Animations | rig (tool) | rig source, not spawned |
| `kk.anim.mannequin_medium` | Character Animations | rig (tool) | rig source, not spawned |
| `kk.mm4.robot_one` | Mystery Monthly drop 4 | sci-fi |  |
| `kk.mm4.robot_two` | Mystery Monthly drop 4 | sci-fi |  |
| `kk.mm4.spaceranger` | Mystery Monthly drop 4 | sci-fi |  |
| `kk.mm4.spaceranger_flightmode` | Mystery Monthly drop 4 | sci-fi |  |
| `kk.mm5.combatmech` | Mystery Monthly drop 5 | sci-fi |  |
| `kk.mm6.4gtn` | Mystery Monthly drop 6 | sci-fi |  |
| `kk.mm6.4gtn_forgotten` | Mystery Monthly drop 6 | sci-fi |  |

**Weapon / held props to drop with them** (modern or sci-fi; the Weapons pack, Skeletons and the medieval Mystery
Monthly props stay): Adventurers `shotgun`, `turret_base`, `ammo_crate*` (engineer kit, ambiguous with him); drop 4
`gun`, `shotgun`, `grenade`, `muzzleflash*`, `ballistic_shield_*`, `spaceranger_*`, `clown_*`, `balloon*`,
`juggling_pin_*`, `car`, `cone`, `firehydrant`, `stopsign`, `roofrack_empty`, `robot_chargingstation`,
`actionfigure_head_*`, `guitar`; drop 5 `combatmech_*`, `laserbeam`, `landingimpact`, `toy_train_*`,
`toy_workbench*`, `glue_*` (helpers, ambiguous); drop 6 `marksman_rifle`, `toysoldier_rifle`, `toysoldier_trumpet`,
`4gtn_katana`, `magicalgirl_wand` (ambiguous), `hoarder_*` (ambiguous).

**Firearms (Loïc, 2026-11-06: a pistoleer profession; D19 now allows firearms with a fantasy look: flintlock,
blunderbuss, musket, ornate pistol; no modern or sci-fi guns).** Reviewed on renders:
[toy soldier with its rifle](img/guns-toysoldier.jpg) · [every gun / ranged / explosive prop, 1 m grid](img/guns-sheet.jpg).
Proposal, pending Loïc:

| Verdict | Props |
|---|---|
| **Fits** | `mm6.toysoldier_rifle` (wooden musket, bayonet), `adv.shotgun` (wood and steel, blunderbuss-like), `adv.smokebomb`, `platformer.bomb_a.*` (round fused bomb), `mm4.muzzleflash*` (VFX), Hex cannons (curated already); crossbows (`adv.crossbow_*`, `skeletons.skeleton_crossbow`: ranged, not firearms) |
| **Out** (modern / sci-fi) | `mm4.gun` (assault rifle), `mm4.shotgun` (pump), `mm4.grenade`, `mm4.ballistic_shield_*`, `mm6.marksman_rifle` (scoped sniper), `proto.gun_pistol` / `gun_rifle` / `gun_sniper` (toy blasters), `mm4.spaceranger_rifle`, `mm5.combatmech_minigun`, `mm5.laserbeam`, `adv.turret_base`, `proto.ammo_box` / `ammo_magazine` / `bullet`, `holiday.snowball_cannon`, `platformer.cannon_base.*` |
| **Ambiguous** | `mm4.clown_bomb` (cartoon bomb with a face), `adv.ammo_crate` (wooden: a powder crate) |

Characters affected: `toysoldier` → **fits** (nutcracker musketeer); `engineer` → fits if `adv.shotgun` fits (kit minus
the turret); `marksman` and `survivalist` stay modern.
**Gap: no fantasy pistol in the collection** (only the proto toy blaster and drop 4's modern `gun`). The pistoleer
needs one built: a Blender builder-script asset (~0.5 day per gun with LODs) or a kitbash of `adv.shotgun`.

The toy-soldier render also shows the identity grip: the rifle points back and sideways from `handslot.r` (AVATR M1's
grip corrections, §5).

**Texture arrays after D19** (same measurement, §1.1):

| Curated set | 512² layers | 1024² layers | Characters 512² / 1024² | GPU memory |
|---|---:|---:|---|---:|
| Medieval-fantasy + rig | 20 | **3** (`barbarian`, `paladin`, `cleric`) | 28 / 5 | **11.2 MB** |
| + all ambiguous | 27 | 6 (+ `protagonist`, `hoarder`, `magical_girl`) | 37 / 9 | 17.8 MB |
| Everything (before D19) | 32 | 13 | 44 / 19 | 29.4 MB |

`marksman` is modern, so it leaves with D19 and its packing question disappears; `actionfigure` too. Of the 20
multi-material characters, 11 stay (paladin ×2, clanker if kept, 6 skeletons, witch, cleric, lorekeeper,
protagonist_a if kept).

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
