# AVATR — character presentation (prototype)

**Owner:** `mmo-avatr` — [session](https://claude.ai/code/session_01UCUestHmC75DWuUB3FNKFi), coordinated by `mmo-main`
**Date:** 2026-11-06
**Status:** ⏸️ **paused 2026-11-07** (Loïc), except slice 1: **S1 character layer ✅ 2026-11-07, accepted by mmo-main** (`@mmorpg/avatr` for CLINT, API agreed with mmo-clint; only CLINT integration questions + RENDR stewardship while paused). Approved by `mmo-main` (2026-11-06). M0 ✅ · M1 ✅ · M2 🔄 (foot slide ✅ accepted by Loïc 2026-11-07, foot IK later; perf-window items left) · M3 ✅ decided (reviewed 2026-11-07; street tier policy = option C + shadow LOD + tier reception, Loïc 2026-11-07; weak-GPU t ⏸️ Loïc) · M4 ✅ (foot IK spike ⏸️ later, Loïc) · M5 ✅ (report.md summary: verdict, acceptance, gaps) · RENDR extracted (steward); detail in §10

> **Resume here (paused 2026-11-07)**
> - **Allocation task (CLINT, 2026-11-08): STOPPED mid-way per Loïc (token budget), uncommitted.** Layer 23 -> 1.2 kB/frame at 100 remotes
>   (`layer.html` heap sampling; guard added to `layer-check.mjs`, passes): no Math.hypot, per-slot Float64Array state, array-form helpers
>   (`headingAt`, `locomotionAt`, `selectTierAt`, `VatPlayer.updateAt`, `Mixer.setLocomotionFrom`), `InstanceBatches.at` placement, padded
>   class-mesh bounds, mixer locomotion helpers inlined. vat/multidraw/partidx/street/vskin/mix-metrics + vitest 78/78 green;
>   **play-check FAILED on the last run, cause not investigated** (mixer inlining is the suspect; backup `mixer.bak-alloc` in the session scratchpad).
>   Resume: diagnose play-check first, or revert the mixer.ts part.
> - **Slice 1 (S1 ✅):** `@mmorpg/avatr` delivered to mmo-clint (`src/index.ts`, page `/layer.html`, guard `node scripts/layer-check.mjs`).
>   Next asks come from CLINT integration only (combat requests `play(id, request)`, attachments, swim clips arrive with later slices).
> - **Weak-GPU fix order** (still to propose; Mac attrib run `tools/perf-trace/remote-results/2026-11-07T08-55-52-399Z-weak-gpu-attrib.json`,
>   street t6 GPU p50 at 2 048): full 46.5 ms · skip 32.7 (now the default) · one 21.3 · off 15.4 · nolerp 22.4 (−52 %) ·
>   classic bone-row path (`multidraw=0`, no VAT, 16.2 M tris) 22.5 at CPU 7.2 ms. To explain: nolerp ≈ classic, so a VAT fetch costs
>   the same as a bone-row fetch; the two-frame lerp (+ crossfade / hit tracks) doubles the fetches. Candidates: nearest frame on the
>   far tiers (81 % of the VAT characters on the street), 3-texel affine bones, classic path for the VAT tier (moves cost to CPU).
>   Then one confirming Mac run, then the **weak-GPU t** decision (Loïc).
> - **M2 perf-window items:** CPU vs N concurrent requests (1…6), GPU re-measure in a clean window, Large retarget grade.
> - **Foot IK spike:** ⏸️ later, Loïc.
**Depends on:** ASSET (catalogue + `@mmorpg/asset` TS reader). **Consumed by (later):** CLINT, through the AVATR package
(RENDR underneath once it exists).

> Prototype brief: [`prototypes.md` §4](../0MAIN/prototypes.md). It answers one question with evidence: **with KayKit
> characters, their two rigs and ~165 clips, and Babylon.js, how good can characters look and move** — assembly,
> customisation, blending and layering, IK, crowd counts at 60 fps. Client-only: no server, no C#. The pure animation
> core survives into the real module; the lab and bench are throwaway.

**Priorities (Loïc, 2026-11-06), overriding the rest of this document where they differ:**
1. **Animation mixing must work very well**, absolute: many requests at once (walk + hit, run + attack + hit + look-at),
   driven by gameplay events, on the hero AND on near/mid remote characters (§4.3).
2. **Perf baseline = SWG**: match or beat its crowd at the same frame budget, same method (§6).
3. **LOD for rendering and animation**, thresholds as parameters, cost per tier and the visual threshold where each
   simplification becomes invisible are first-class results (§6).
4. **IK scope:** look-at and point-at are musts; foot IK is nice-to-have, decided by Loïc after a costed spike; 2H hand IK
   only if cheap (§5).
5. **Variety beyond SWG:** per-region colours (pants, shirt, skin, hair) and uniform size per character, on the crowd
   too (§3).

---

## 1. Constraints taken as given

| Source | Constraint |
|---|---|
| D6 | `useLargeWorldRendering`; the crowd test also runs 10 km from the origin (thin instances + baked bones under floating origin) |
| D12 | Right-handed scene set before any load; glTF data verbatim, no mirror |
| D15 | KayKit 1:1, characters as shipped (Mannequin_Medium 2.20 m); readers never rescale |
| D16 | +Y up, East = +X, North = −Z; character front = glTF +Z; no heading encoded beyond that until MOTOR fixes one |
| §1 prototypes | Assets only via the catalogue/reader on 5300; web on 5331; perf panel; seed/params in the URL; report + img |
| R5, R8, R9 | No mutable statics; lab runnable alone; time is a parameter (the pose core takes `dt`, never reads a clock) |
| Brief | Not MOTOR (throwaway mover), not MINDS, no networking, no combat logic |

## 2. What the published set already tells us (measured 2026-11-06, catalogue 7)

Probed from `asset serve` (descriptors + GLB JSON chunks). These facts shape the design; each is re-checked by an
automated test in M1.

| Fact | Consequence |
|---|---|
| 64 characters: 54 Rig_Medium (2.09–2.99 m, incl. Mannequin_Medium: 21 joints, no handslots), 10 Rig_Large (3.79–4.69 m, incl. Mannequin_Large) | Two rigs, one code path (bind by name) |
| Inverse bind matrices (ASSET, 1e-3): all 54 Medium identical to each other and to the Medium animation files; 9 of 10 Large identical, Mannequin_Large differs on `head` only (0.115 m) and matches the Large animation files | Medium parts swap freely. Large parts swap among the 9; Mannequin_Large excluded from Large part swaps |
| One skin, one material, one embedded 1024² texture per character (2 on `actionfigure`, 3 on `marksman`, 0 on `orcraider`); parts are separate meshes: **6–13 draw calls per character** | Crowd path must merge parts → 1 mesh; textures are per character, so a merged crowd needs a texture array (§6) |
| **Every clip animates translation on all 23 joints** (+ scale on 22–23) | Translation channels override each character's own rest pose → this *is* the head pop (§4.5) |
| Rig_Large animation files rest `head` at y 1.025; the 9 `rest_differs` characters at 1.140 (+0.115 m) | Playing any clip sinks those heads 0.115 m into the torso |
| `root` translation constant 0; `hips` X/Z constant 0, only Y bobs (Walking_A, Running_A, both rigs) | **All clips are in place.** No root motion to extract (§4.6) |
| Rig_Medium: 119 clips. Walk: fwd A/B/C, backwards. Run: A/B, strafe L/R (run only), holding bow/rifle. No walk-strafe, no run-backward, no turn-in-place | Directional locomotion needs orientation warping (§4.2) |
| Rig_Large: **34 clips**. Walk/run fwd only, dodges, 15 melee, idle/hit/death, flex, transform. No strafe, backward, jump, ranged, magic, tools, interact | Large characters are under-animated; test Medium clips on Large through the translation-delta retarget (§4.5) |
| Clips carry `T-Pose` and zero-length `*_Pose` entries (Death_A_Pose, Skeletons_Death_Pose…) | Pose clips are single-frame holds, not loops; T-Pose excluded from validation stats |
| Weapons: `adv` 58, `weapons` 48, `skeletons` 19, plus character-specific props in `mm4`/`mm5`/`mm6` (katana, pitchfork, barn-door shield…); all `kind: prop`, no grip data | Attach at `handslot` with identity first; grips/hand family come from ASSET A4 (§8) |

## 3. Assembly model

A character instance is **one skeleton + a set of part meshes + attachments + a material state**:

```
CharacterSpec { base: assetId, parts: {slot → partRef | none}, attach: {socket → assetId}, palette: variantRef }
```

- **Base**: a `character` asset. Its skeleton becomes the instance's; its parts are the default per slot.
- **Parts**: mesh nodes of any character **on the same rig** whose inverse bind matrices match the base's (verified, not
  assumed: M1 checks IBM equality across the 54 Medium characters, as SWG's `rigOffset` did). A borrowed part re-binds
  to the instance skeleton by joint name and brings its own material/texture (+1 draw call on the CPU path; a texture
  layer on the crowd path).
- **Slot rules** (exclusive, replaces): until ASSET publishes slots, a lab-local table maps today's raw node names
  (`*_ArmLeft`, `*_Helmet`, `*_Cape`…) to the slots of §8. It exists only to produce the A4 request; the module reads
  ASSET's field. Example of a rule KayKit already implies: `paladin_with_helmet` has a `Paladin_Helmet` and *no*
  `Paladin_Head` → a helmet can **replace** the head slot, not just cover it.
- **Attachments**: an asset parented to a socket node (a joint, or a joint + offset socket from ASSET). Weapons/shields
  in `handslot.r` / `handslot.l`; Mannequin_Medium has no handslot → no attachments, reported.
- **Region colours (player customisation)**: pants, shirt, skin, hair (if the atlas separates it). Expected winner:
  **shader palette remap** — a per-character **region mask** (atlas cell → region id, an A4 request) + a per-instance
  region → colour table (4 regions × RGB, instanced attributes on the crowd, uniforms on the hero). The remapped colour
  keeps the cell's vertical gradient: `out = regionColour × luminance(albedo) / luminance(cellBase)`. Same material
  plugin on the hero and the crowd paths. Compared in M1 against (a) alternative textures (ASSET bake) on looks, GPU
  memory and shader cost. Until ASSET publishes masks, the lab hand-authors masks for 3 characters to measure (open
  point 7).
- **Uniform size**: one scale per character, ±10–15 % to start (limits are a gameplay call). Clips are unaffected by a
  uniform scale (the retarget is relative to the character rest, §4.5). Hero: root node scaling; crowd:
  in the thin-instance matrix. MOTOR will need the scale for the body size (noted for `mmo-main`).
- **Material state**: one PBR (or Standard, measured) material per texture, shared by every instance that uses it.

## 4. Animation design

### 4.1 Pose pipeline — own core, Babylon as the writer

Proposed: a **pure TS pose core** (no Babylon import) evaluates every pose; Babylon only receives the result, written into
the skeleton's joint `TransformNode`s in `scene.onAfterAnimationsObservable` (after Babylon's own animation step, before
skinning). Clips are extracted once per **animset** into compact SoA tracks shared by every character of the rig.

```
clip tracks ─► samplers ─► blend space ─► layers (masked override) ─► additive ─► IK ─► write local TRS to joints
                              ▲ sync groups (foot phase)        ▲ cross-fades           ▲ ground / targets
```

Why not Babylon's native blending (`AnimationGroup.weight`, `AnimationGroupMask`, `MakeAnimationAdditive`):
- no **sync groups**: walk and run cycles of different lengths blended by weight drift out of phase → feet scissor;
- per-property weight normalisation makes "upper body overrides, lower body keeps locomotion" depend on mask + weight
  bookkeeping across groups, hard to reason about and to test;
- IK must run on the blended pose anyway, so the pose has to exist in our hands;
- a pure core is unit-testable without a GPU (R7) and is exactly what the crowd baker samples (§6), so the hero and the
  crowd play the same poses.

Guards (review):
- **One writer.** Babylon's AnimationGroups never play on nodes the core writes: groups are loaded with
  `animationStartMode: NONE`, read once for their keys, then disposed. Tested: zero running groups on a driven skeleton.
- **The 1 ms budget (hero + 50 near) is the M2 gate**, and it counts the whole path: sampling + blending + IK + node
  writes + world-matrix/skeleton update, not sampling alone.

Fallback if the core loses on cost or quality: native groups for the crowd-mid tier only.

### 4.2 Locomotion blend space

2D space over (forward speed, lateral speed) in the character's frame, points placed at each clip's **measured natural
speed** (stride analysis, §4.7):

| Point | Rig_Medium clip | Rig_Large |
|---|---|---|
| idle | Idle_A (Idle_B as random idle) | Idle_A / Idle_B |
| walk fwd | Walking_A | Walking_A |
| run fwd | Running_A | Running_A |
| walk back | Walking_Backwards | — (retargeted Medium, §4.5) |
| run strafe L/R | Running_Strafe_Left/Right | — (retargeted Medium) |

- Triangulated barycentric blend; all locomotion clips in one **sync group** by normalised foot phase.
- **Missing walk-strafe / run-back → orientation warping**: lower body (hips → legs) yawed toward the velocity up to
  ±60°, spine/chest counter-rotated so the torso keeps facing; beyond that, backward or strafe clips take over.
- Playback rate = speed / natural speed, clamped [0.7, 1.4]; outside that, the next point dominates.
- Turning in place: hips yaw lag + step trigger (no clip exists); measured as a gap if it reads poorly.

### 4.3 Mixing: events → animation requests → layers

Gameplay (later COMBT/CLINT, and the lab's scripted scenarios now) only **emits events** ("hit from the left, heavy",
"cast fireball", "attack swing 2") plus a continuous **locomotion input** (local velocity, grounded, stance). AVATR
resolves each event into an **animation request** from a **data table** and plays it on a layer. No game code ever picks
a clip or a weight. Concurrency is the normal case: base locomotion + 1–2 upper-body actions + several additive
reactions + look-at/point-at, every frame.

**Request** (data, one row per event variant):

| Field | Meaning |
|---|---|
| `clip` or `clips` | role(s) resolved per rig/stance (`attack.1h.swing2` → `Melee_1H_Attack_Slice_Diagonal`); a random pick among variants is seeded per character |
| `layer` | `base`, `action`, `hold`, `react`, `procedural` (table below) |
| `mask` | named per-joint weight set |
| `mode` | `override` or `additive` |
| `priority` | integer; decides slot ownership on a full layer |
| `envelope` | fade-in s, fade-out s, curve (inertial for overrides, smoothstep for additives) |
| `length` | clip duration × rate, `loop`, or `until_stopped` |
| `interrupt` | what it cancels on entry (`action`, `react.same_class`, `all`) and what may cancel it |
| `stack` | for additives: `restart` (one instance, envelope continues from current weight), `stack ≤ n`, `ignore_while_active` |
| `sync` | optional: `locomotion_phase` (start at the matching foot phase, keep phase-locked) |
| `when_moving` / `when_still` | mask/layer override: an attack is full-body when still, `upper` when moving |

**Layers** (evaluated bottom-up into one pose, then procedural):

| Layer | Slots | Content | Mode |
|---|---|---|---|
| `base` | 1 (+ the outgoing one while fading) | locomotion blend space (§4.2), or a full-body state: jump, dodge, death, sit/lie, tool loops, emote when still | override |
| `hold` | 1 | persistent upper pose: weapon stance, holding an item, aim idle (`Ranged_Bow_Aiming_Idle`) | override, masked |
| `action` | 1 (+ outgoing) | attacks, casts, shoot/reload, interact, use item, throw, block | override, masked |
| `react` | up to 4 | hit reactions (clip additive) + **hit impulse** (procedural spring additive, §4.4) | additive |
| `procedural` | — | look-at, point-at, (IK, §5) | post |

**Weight and normalisation rules** (stated so every combination is well defined):
- An override layer composes per joint as `pose_j = nlerp(below_j, layer_j, w_layer × mask_j)`; weights stay in [0, 1], so
  the result is always a valid pose with no global renormalisation and no dependence on how many layers are active.
- Inside a layer, outgoing and incoming requests cross-fade by inertial blend; their weights sum to 1 by construction.
- Additives sum as per-joint rotation deltas scaled by `envelope × mask`; the **summed delta is capped** (default 35° per
  joint, a parameter) so spammed hits cannot accumulate past a plausible pose; every additive's delta decays to identity
  at its end (drift check ≤ 1°, M2).
- Procedural layers run last, each with its own weight envelope, so look-at survives any clip change underneath.

**Interrupt and stacking rules** (defaults, data):

| New request | Running | Result |
|---|---|---|
| `die` | anything | every layer fades out in 0.1 s; `base` plays death, holds the pose; all new requests except `revive` ignored |
| heavy hit | `action` (attack, cast) | action fades out in 0.1 s (interrupted, reported back to gameplay); a full-body or upper flinch plays on `action` for its length |
| light hit | `action` | action continues; additive hit + hit impulse on `react` |
| hit | same-class hit | `restart`: one instance, its envelope continues from the current weight (no pop, no accumulation); a 2nd class (e.g. block hit) may stack |
| attack | cast (channel) | cast is interrupted only if the event says `interrupts_cast`; otherwise the attack is queued (one deep) |
| attack | attack | combo: the next swing starts at the current one's cancel window (clip event `cancel`, §4.7), else queued |
| dodge / jump | `action` | dodge cancels `action`; jump keeps it if the clip is `upper_ok` |
| locomotion change | `action` | never interrupts; the upper mask keeps the legs on the blend space, phase continuous |
| `look_at` / `point_at` | — | always mixable; disabled during death |

**Vocabulary (contract AVATR will own toward COMBT/CLINT):**

| Event | Parameters | Default request | Status (M3 code) |
|---|---|---|---|
| `locomotion` (continuous) | local velocity (m/s), grounded, stance (`unarmed`, `1h`, `2h`, `dual`, `bow`, `rifle`, `staff`, `shield`) | `base` blend space per stance | ✅ velocity (forward + lateral, + left); `stance` via `setStance` (M4: idle / run / block / swings per stance, 0.3 s cross-fade); `grounded`: the host sends `jump` phases |
| `attack` | family, swing index, rate | `action`, still: `full` / moving: `upper` | ✅ still `full` / moving `upper`; swings per stance, combos at the clips' `cancel` phase (one press queued), `swing` param starts at a given swing; `family` = the stance, `rate` ignored |
| `cast` | kind (`shoot`, `raise`, `channel`, `summon`), duration | `action`, `upper` when moving; `channel` loops until `cast_end` | ✅ `shoot`, `raise`, `channel`, `summon` (M4); `duration` ignored |
| `cast_end` | outcome (`done`, `interrupted`) | fade `action` | ✅ (`outcome` ignored) |
| `hit` | direction (front/back/left/right or a vector), strength (`light`, `heavy`), body part (optional) | light: `react` additive + impulse; heavy: `action` flinch + impulse | ✅ strength + direction vector (impulse); body part ignored. VAT tier: full-body switch, or additive slot with `?vathit=1` |
| `block` / `block_end` / `block_hit` | — | `hold` block pose; `react` block hit | ✅ (`block_hit`: additive on `react`, upper mask, M4) |
| `dodge` | direction | `base` full-body, short | ✅ front/back/left/right (M4), root motion from the published displacement |
| `jump` | phase (`start`, `air`, `land`) | `base` | ✅ start chains into the air loop, land plays once (M4) |
| `die` / `revive` | direction (optional) | `base` death hold / spawn | ✅ both (direction ignored); VAT tier too (fixed in the M3 review: it listened for `death`) |
| `look_at` | target point or entity, or none | `procedural` | ✅ procedural (`core/aim.ts`), an API call on the character, not a `Mixer.event` |
| `point_at` | target, arm (`l`/`r`) | `procedural` (+ `hold` aim pose if the stance has one) | ✅ procedural, API call as `look_at`; the `hold` aim pose not used |
| `emote` | name (`wave`, `cheer`, `flex`…) | `base` when still, `upper` when moving if `upper_ok` | ✅ `wave`, `cheer`, `flex` (M4; Flexing has no Medium clip: refused there); no name = first present |
| `interact` / `use_item` / `pick_up` / `throw` | — | `action`, `upper` | ✅ (M4) |
| `tool` / `tool_end` | kind (`chop`, `dig`, `hammer`, `fish`, `saw`, `pickaxe`, `lockpick`) | `base` loop | ✅ all 7 (fish: cast → idle loop) (M4) |
| `sit` / `lie` / `stand` | chair, floor | `base` down → idle → up | ✅ chained down → idle; `stand` plays the matching up clip (M4) |

The code's event names match this table (`Mixer.event`, `VatPlayer.event`); request-table keys (`hit_light`, `hit_heavy`,
`channel`) are refused as events (unit test). Every row is driven from the keyboard by the M4 play scene (`?play=1`) and checked by `web/scripts/play-check.mjs` (real key presses).

Masks (named, defined by joint **name**, shared by both rigs): `full`; `upper` (spine 0.5, chest, head, both arms,
hands, handslots); `lower` (hips, legs); `torso` (spine, chest); `head`; `arm.l`; `arm.r`.

**Mixing across LOD tiers** (§6): near and mid keep the full request model (a mob walking while hit is the common case);
far keeps only the highest-priority request as a single clip; the VAT tier's behaviour under mixing is decided by
measurement among (a) a hit additive slot in the shader, (b) promoting the body to the skinned mid tier while a mixing
request is active, (c) graceful degradation to a crossfade; the visual cost of each is reported.

### 4.4 Additive and cross-fades

- Additive clip = `q_ref⁻¹ · q_clip` per joint against its first frame (Hit_A/B, Melee_Block_Hit); applied with a weight
  envelope. Checked for drift: the last frame's delta must return near identity.
- **Directional hits**: KayKit has no directional hit clips (Hit_A/B face front). Direction comes from a **procedural
  hit impulse**: a critically damped spring per joint on hips, spine, chest, head (and the struck arm), kicked by an
  angular impulse about `up × hitDir` scaled by strength, layered with the front-facing clip additive at reduced
  weight. Cheap (4–5 springs), works from any direction, and restarts cleanly under spam.
- Cross-fades: inertial blend over 0.15–0.25 s (per transition), not a linear pose lerp, to remove the velocity pop when
  the source is mid-swing. Quaternion blends use nlerp with hemisphere alignment; SWG's lesson applies: renormalise.
- State machine above the layers: locomotion ↔ jump (start/idle/land) ↔ dodge ↔ death ↔ sit/lie (down/idle/up) ↔ tool
  loops; transitions declared as data, tested as pure logic.

### 4.5 Retargeting and the Rig_Large head pop — translation-delta retarget (measured, M1)

**Deviation from the approved design, recorded:** the design proposed a *rotation-only* retarget, conditional on the M1
precondition "no joint but `hips` carries a time-varying translation". **The precondition failed**: the audit over all
14 animsets found authored translation motion on `upperleg.l/r` (Running_A z ±0.10 m: hip swing), `upperarm.l/r`
(shrugs) and `handslot.l/r` (weapon motion in the hand) in 12 of them. Dropping it would strip real motion. Per the
approved fallback ("keep exceptions as deltas"), generalised to every joint:

  `t = restCharacter + (tClip − restAnimset) × s`, with `s = hipsRest(character).y / hipsRest(animset).y`

- A joint keyed at the animset rest throughout (the Large `head`) gets exactly the character's rest: the pop is gone.
- Authored motion is kept as a delta, scaled with the rig (`s` = 1 inside a rig, ≈ 2.56 Medium → Large).
- Channels whose delta is zero throughout are dropped (the pose keeps the character rest): Walking_A goes from 69 to
  ~25 channels.
- Rotations are kept as authored; scale channels only when not constant 1 (4 clips animate scale: Spawn_Air,
  Spawn_Ground, EXPERIMENTAL_Medium/Large_Transform).
- Implementation: `core/retarget.ts`; unit tests with asymmetric data in `test/core/skeleton.test.ts`.

**Evidence** (`web/scripts/validate-clips.mjs`, all 64 characters × every clip of their rig at 30 Hz: 7 418 clip
bindings, 370 798 sampled poses, raw JSON in `AVATR/generated/clip-check*.json`):

| | Verbatim clips | Translation-delta retarget |
|---|---|---|
| Head–chest distance error, 9 `rest_differs` Large characters | **115.0 mm** (head sunk into the torso) | **≤ 0.00025 mm** |
| Same, Medium characters and Mannequin_Large | ≤ 0.0004 mm | ≤ 0.0002 mm |
| NaN / degenerate / bone-length failures | — | **0** |
| Skinned-vertex AABB vs bind (non-scaling clips) | ≤ 1.0× | ≤ 1.57× (limit 2×) |
| Core FK vs Babylon world matrices at rest | 0.0007 mm | 0.0007 mm |
| Facing (+Z: left arm at +X, toes ahead) | 64 / 64 | 64 / 64 |

Images: `img/m1-orcbrute-head-pop-before.png` / `img/m1-orcbrute-head-pop-after.png`.

The same rule makes **Rig_Medium clips playable on Rig_Large** (same names, deltas scaled by `s`). M2 grades it on the
missing Large clips (strafe, backward, jump, ranged, interact).

### 4.6 Root motion vs in place — decision: in place

The clips contain no root motion (§2), so the decision is forced: **the mover owns displacement; animation follows the
mover**. Consequences:
- locomotion rate is driven by speed (§4.2) — foot slide is the metric;
- one-shots that move the body (dodges 0.33–0.40 s, Melee_1H_Attack_Jump_Chop, Melee_2H_Attack_Spin) get a displacement
  **curve** measured from the planted-foot trajectory, published as clip metadata, so the mover (later MOTOR) can apply
  it server-side and stay authoritative.
This matches MOTOR's authority model (D8): no animation ever moves the character on its own.

### 4.7 Clip analysis (lab tool)

Run once per animset, output a JSON table (evidence for the A4 request, §8):
- natural speed (m/s) from the planted foot's velocity; foot contact intervals (L/R phase); loop or one-shot
  (first/last frame equality); pose clips; displacement curve for moving one-shots;
- event candidates: footstep (contact start), hit frame (max hand speed in Melee_*), release (Ranged_*).
Stopgap rule (agreed with `mmo-main`):
- the analyser (`core/`, pure TS) is the measuring tool; its JSON goes to ASSET through `mmo-main` as a curation input
  (`ASSET/curation/clips.json`); ASSET validates it and publishes it in `animset.clips[]`;
- until then the lab reads **one** file, `web/src/STOPGAP-clip-metadata.json`, marked as such;
- **never two sources**: when ASSET publishes the fields, the lab switches to them and deletes the file in the same
  change.

## 5. IK

All solvers are analytic, in the pose core, run on the `procedural` layer after the other layers, on local transforms.

| Solver | Status | Chain | Method | Target |
|---|---|---|---|---|
| Look-at | **MUST** | chest → head (no neck joint in KayKit) | distributed yaw/pitch: chest 30 %, head 70 %, limits ±70° yaw / ±40° pitch, critically damped, weight envelope | point or entity in world space |
| Point-at | **MUST** | upperarm → lowerarm → hand (l or r) | two-bone analytic toward the point, elbow pole from the animated elbow, shoulder cone limit (±100° from the rest direction), reach clamp; chest yaw assists beyond ±45° | point or entity in world space |
| Foot placement | nice-to-have, **Loïc decides after the spike** | upperleg → lowerleg → foot (+ toes) | two-bone analytic, pelvis drop by the lower foot's offset, foot pitch/roll to the ground normal ±35°, weight = foot-contact curve | ray per foot to the ground |
| Two-handed hand IK | only if cheap | upperarm.l → lowerarm.l → hand.l | two-bone analytic | weapon's secondary grip (§8) |

**Foot IK spike** (M4, before building it): a half-day prototype of the two-bone solver + rays on the test terrain,
reporting (1) the dev cost estimate to production quality (pelvis smoothing, contact curves, stairs, LOD fade), (2) the
measured runtime cost per character (µs, rays included) and per tier, (3) a recording of what it fixes. Loïc decides.
2H hand IK reuses the point-at solver; kept only if the 2H clips show a visible off-hand gap and the cost is < 2 µs.

Plain Babylon `BoneIKController` / `BoneLookController` are not used: they drive `Bone`s, while glTF animation drives the
linked joint nodes, and mixing both writers is order-sensitive. One writer (§4.1) avoids it.

Metrics: look-at/point-at flips over a 360° target orbit, limits respected, aim error at the hand/fingertip ≤ 2 cm
within reach, angular velocity rule on enable/disable; foot IK (spike) hover/penetration, pelvis jitter; CPU µs per
character.

## 6. LOD and crowd strategy

### 6.1 Baseline: SWG (relayed by `mmo-main` from swgclient-p2)

SWG: 7950X + RTX 4070 Ti, Chrome, WebGL2, DPR cap 1.5. Hero = one skinned clone driven by a pure graph; everyone else =
merged outfit meshes, thin-instanced, skinned on the GPU from a baked RGBA32F atlas (23 bones × 4 texels/row, 24 fps),
2-clip shader crossfade, rate from speed. Caps: 2 048 bodies, 4 ms/frame character budget (never approached), 57 draws
(19 outfits × 3 LODs) + shadows. Mesh LOD by projected height, 15 % hysteresis: ≥ 150 px LOD0, 40–150 LOD1, 7–40 LOD2,
< 7 px sprite band. Animation LOD = mesh LOD only, by design: on VAT a playing clip costs no CPU. Skinned clones: 200 =
15 ms CPU, 500 = 27 fps. Physics-session POC (not SWG): 5 000 agents in 1.48 ms, 57 draws. **SWG never measured a
crowd-only ms-vs-N curve**: AVATR measures it, for both.

**Targets (M3 ACs):** 2 048 crowd bodies + 1 hero at 60 fps within ≤ 4 ms of character frame time (CPU and GPU measured
separately), draws ≤ 60 + shadows; then N pushed to the 4 ms limit (stretch reference: 5 000 @ 1.48 ms); ms vs N
curves (CPU, GPU) with shadows on/off; atlas + texture-array memory.

### 6.2 Animation LOD tiers (distance thresholds are parameters)

| Tier | Default range | Path | Animation kept | Update |
|---|---|---|---|---|
| near | < 15 m | CPU pose core + Babylon skinning | everything: all layers, additives, hit impulse, look-at, point-at, (foot IK if adopted) | every frame |
| mid | 15–40 m | CPU pose core + skinning (or VAT + promotion, measured) | all layers + additives + hit impulse + look-at/point-at; no IK | every frame |
| far | 40–80 m | CPU pose core, single clip | highest-priority request only, crossfade on change, no layers/additives | every k-th frame, k ∈ {2, 3, 4} measured |
| farthest | > 80 m | VAT thin instances | 2-clip crossfade (+ hit additive slot if §4.3 (a) wins) | GPU only |

- Every threshold, `k` and the hysteresis are runtime parameters (lab sliders + URL).
- **Measured per tier:** CPU µs per character (whole path: sampling, mixing, procedural, node writes, skeleton/world
  matrices, bone upload), GPU cost, and the **visual threshold**: the distance where the simplification becomes
  invisible, found by rendering the same scripted scenario at tier T and T+1 side by side at increasing distances and
  measuring the per-pixel difference on the character's screen footprint (interior and edge pixels separately, §6.3;
  recordings for Loïc's eye). That curve is a first-class result in the report.
- On the VAT tier, decimation is not re-implemented (SWG found it buys nothing); only mesh LOD + crossfade, re-checked
  once by measurement.

### 6.3 Mesh LOD

Character LODs: ASSET rev 11 (lod0/1/2, each with `error_m`). **Switch distances derive from `error_m`** (reader
`lodSwitchDistances`): level k from `d_k = error_m(k) × f / t`, with f = pixels per metre at 1 m (935 at 1080 p,
60° vFOV) and t the allowed error in pixels, **a per-hardware-class parameter (D23)**. Hysteresis 15 % on top. This
replaces the fixed projected-height bands (agreed with ASSET via `mmo-main`).

Catalogue (64 characters): lod1 `error_m` 0.107 / **0.121** / 0.292 (min / median / max), lod2 0.32 / **0.362** /
0.875. Visual check (`img/m1-lod-bands-rogue.png`, `web/scripts/lod-sheet.mjs`): lod1 is indistinguishable from lod0
at 150 px; lod2 loses the face at 80 px and holds from ~40 px. `error_m` is a worst-case deviation (eye shapes,
silhouettes), so t = 1 px is far too conservative (lod1 only below 19 px tall). **Desktop class: t = 6 px**,
which puts the median lod1 at 19 m (~113 px tall) and lod2 at 56 m (~38 px tall), matching the visual check. Weaker
classes raise t. **Accepted by `mmo-main`**: t is ONE per-class parameter, shared with props and TERRA's impostors.
Vertex budget (D23), catalogue 28: rev 22 keeps faces, at a cost: median triangles lod1 = 51 % of lod0 (was 34 %), lod2 = 37 % (was
22 %); max lod1 8 165 (hoarder). The window #3 GPU slopes predate it and are re-measured in the next window.

Comparison metric (`web/scripts/lod-threshold.mjs`, exact magenta key `?key=1`): pixels split into edge (one level only,
or ≤ 2 px from either silhouette) and interior. Geometry loss reads on edges; a shading offset reads as an interior
luminance shift. Rogue lod0 → lod1 interior shift: +0.09/255 at 420 and 150 px, +0.6/255 at 40 px. It is identical
on the instanced and direct paths: there is **no brightness offset** (the earlier "lod1 brighter" was the old metric's
background mask).

### 6.4 Rendering paths

**Instancing first (D21, approved 2026-11-06).** Draw calls and GL state changes are first-class costs; draws must stay
flat or sub-linear in N. Since the pose core produces the skin matrices itself (direct skinning, fix 1), every tier but
the hero is instanced the same way; the tiers differ only in **who fills the bone rows**:

| Tier | Who writes the character's bone rows | Draws |
|---|---|---|
| hero | (own skeleton, D21's justified exception: part swaps, IK, debug) | 1 per material |
| near | CPU pose core: full mixing + look-at/point-at (+ IK if adopted), every frame | 1 per (merged mesh × LOD × texture-array batch), any N |
| mid | CPU pose core: mixing without IK | same draw as near |
| far | CPU pose core: single clip, every k-th frame | same draw as near |
| farthest | none: the shader reads the **baked** atlas (SWG `crowd-rig`), 2-clip crossfade | 1 per (merged mesh × LOD × batch) |

- **Dynamic bone texture**: one RGBA32F texture, one row of 23 matrices (4 texels each) per live character; rows packed
  by tier/LOD so a frame's dirty region is one contiguous `texSubImage2D`; double-buffered if the upload stalls.
- **Thin instances** per merged mesh: per-instance row index, region colours, uniform scale, placement. The material
  plugin is the same for the dynamic and baked paths (frame source = row vs atlas clip/time).
- **Own culling**: Babylon culls a thin-instance mesh as one box, so per-instance frustum + distance culling runs on the
  CPU and compacts the instance buffer; its cost is measured as its own labelled series.
- **Shadows**: the depth pass uses the same skinning (`ShadowDepthWrapper`) and a shadow LOD (no casting beyond `d`,
  measured).
- **Mixing on every CPU tier**: the M2 scenarios run on instanced near characters, not only the hero.
- **Picking** goes through entities, never meshes (SWG lesson; noted for CLINT).
- **Variety and customisation add no draws** (Loïc):
  - colours and scale are per-instance data: N all-different customised characters = the same draws as N identical ones;
  - textures go through the texture array: texture binds per frame stay flat as distinct models grow (state probe);
  - **part swaps** must not turn every combination into its own merged mesh (draws ∝ combinations, up to N). Two designs
    measured against each other on randomised part combinations: (a) **parts as separately instanced meshes** on the
    shared bone rows (all Medium characters share IBMs and rig, so any part binds to any character's rows): draws ∝
    distinct parts × LOD, independent of combinations; (b) **all parts in one shared vertex/index buffer, one
    `WEBGL_multi_draw` instanced call per pass**, each sub-draw's instance range found through `gl_DrawID` in a small
    offset table: one draw call whatever the variety. Merged-per-combination is the baseline it must beat.

Path B (baked) specifics, from SWG lessons:

- bake by evaluating our own samplers (Babylon's `VertexAnimationBaker` bakes the bind pose on glTF rigs);
- fold the mesh world matrix into the baked matrices: Babylon applies a thin instance's matrix **before** the mesh's
  world matrix;
- bind the atlas sampler on the effect, not only the UBO; `ShadowDepthWrapper` or shadows stay in bind pose;
  renormalise normals mid-blend; NEAREST sampling, crossfade in the shader;
- UBOs can be disabled by the user agent: declare the uniforms plainly too; respect the 16-sampler limit; no picking on
  the crowd (go through entities); no per-frame allocation in the request/graph path at 2 000 bodies; per-body state
  keyed by entity id, never by draw index; no unconditional per-frame buffer uploads;
- **merged parts keep UVs** (unlike SWG, KayKit is textured): one texture array of the characters' 1024² textures, a
  per-instance layer index → all Medium characters in one draw per merged mesh; Large likewise. Alternative measured
  against it: bake the texture to vertex colours (SWG-style) — KayKit cells are vertical gradients, so the visual loss is
  measured, not assumed;
- **array memory**: 54 × 1024² RGBA8 with mips ≈ 300 MB uncompressed, not acceptable. Layers are compressed (KTX2
  UASTC → BC7/ASTC, `compressedTexImage3D`, D14) or downsized per character by measured error (gradient atlases are
  mostly flat cells, so small sizes are expected to hold). Array memory reported in M4;
- weapons as thin-instanced meshes skinned at weight 1 to `handslot`, same per-instance clip state as the body;
- the atlas holds translation-delta-retargeted poses per rig (§4.5): one atlas serves every character of a rig.

**Measurement method** (from the M1 baseline investigation, `web/scripts/perf-trace.mjs`): headed Chrome; gate on
**page CPU** (wall time of `scene.render()` measured around the call, plus the pose core), **GPU time**, and the
**missed-vsync count**, never on rAF-interval p95 alone. On one Knight the interval p95 was 17–19 ms while the page cost
0.5 ms (p95 1.3 ms): the slow frames are the GPU process blocked in `DXGISwapChainImageBacking::Present`, with the main
thread idle and no GC; headless makes it worse. Babylon's `frameTimeCounter` is not used (it reported 15–29 ms inside
21 ms intervals).

Also measured: camera close / mid / overhead, at the origin and 10 km away (D6, jitter check); frame ms p50/p95; GPU
time through `EXT_disjoint_timer_query_webgl2` where Chrome exposes it (otherwise GPU-bound runs with CPU work removed).

## 7. Test bench and lab

**Vite app on 5331**: Babylon 9.26.2, Vite 8.3.0, TypeScript 6.0.3, Vitest 5.0.1 (SWG versions); WebGL2; right-handed +
`useLargeWorldRendering` set before loading; URL holds scene, character spec, clip, seed and camera.

| Scene | Purpose |
|---|---|
| Gallery | grid of characters × variants × weapons; parts toggles per slot; screenshots for the report |
| Clip browser | any clip on any character, scrub, skeleton overlay, contact markers, both rigs side by side |
| Locomotion | blend-space debugger: speed/direction pad, weights, foot-slide meter |
| Layers | upper-body attack/cast while moving, additive hits on demand, transition timeline |
| IK bench | test terrain: ramps 10/20/30/40°, stairs 0.2/0.3/0.4 m, bumpy patch, flat; look-at target; 2H weapon |
| Play | keyboard character (WASD, shift run, space jump, mouse yaw, 1–4 actions) on the test terrain, third-person camera |
| Crowd | N characters wandering, path A/B switch, tier distances, origin offset |

- **Throwaway kinematic mover** (`bench/mover.ts`, not MOTOR): fixed 60 Hz step, accel/decel, gravity, ground clamp by
  ray on the test mesh, step-up ≤ 0.4 m, slope limit 45°. Speeds derived from the clips' measured natural speeds.
- **Perf panel**: fps, frame ms p50/p95/p99, draw calls, active meshes, triangles, GPU memory estimate (own accounting:
  textures + buffers + atlases), JS heap, pose-core µs per tier, character counts per tier.
- **Recording**: in-page capture (`MediaRecorder` on the canvas) for the blend/layer/IK videos; screenshots via a hotkey.

**Character texture arrays (agreed with ASSET, built after TERRA's variants revision):** `loadCharacterArrays(scene, catalogue)`
returns per class (`char512` / `char1024`) a mipmapped sRGB 2D-array texture (BC7 → ASTC 4×4 → ETC2 → RGBA8; `format`, `gpuBytes`),
with the sampler's max LOD clamped to the manifest's `max_mip` (cell bleed below ~2 texels). `characterLayer(id)` gives
`{array, layer}`; one layer per source atlas, shared by characters that share it. UVs keep their per-material
KHR_texture_transform (`textureTransformOf(material)`). AVATR: DynSkin samples `sampler2DArray` with a per-instance layer, one material per
class; watch for shimmer at the clamped mip on far instanced characters.

## 8. What AVATR needs from ASSET (A4 request, through `mmo-main`)

**Character LODs — first in A4** (Loïc: LOD is very important): 2–3 levels per character (target ~1.5 k and ~400
triangles, SWG's figures), skinned to the same joints, parts merged per level; `render.lods` filled.

**Region masks** per character: atlas cell → region id (`skin`, `hair`, `shirt`, `pants`, `accent`, `metal`, `fixed`) as
a small R8 texture or a cell table in the descriptor, so per-region colours (§3) work on every character.

**Part slots** on `character.parts` — `{node, slot, replaces?: slot[]}`:
`body`, `head`, `arm.l`, `arm.r`, `leg.l`, `leg.r`, `headwear` (hat, helmet, hood, crown, headband), `face` (glasses,
mask, goggles, visor, face net, cigar), `back` (cape, cloak, backpack, quiver, jetpack, wings, war pack), `shoulder.l`,
`shoulder.r`, `waist` (pouches, leg armour, pelt), `tail`, `extra` (eyes, jaw, exhausts, windup key). `replaces` captures
e.g. `Paladin_Helmet` replacing `head`.

**Sockets** per rig (`{name, joint, pos, rot}`, joint frame, metres), overridable per character:
`hand.r`/`hand.l` (= handslots), `back` (2H / bow / shield sheathed), `hip.l`/`hip.r` (1H sheathed), `head_top`
(headwear swaps, buffs), `overhead` (nameplate, from bounds), `chest` (spell origin, hit FX), `feet` (ground FX). KayKit
has only the handslot joints; the rest are offsets.

**Weapon/shield descriptors** (`kind: weapon` already reserved), for the props listed in §2:
`hand` (`main`/`off`/`both`), `family` (`1h`, `2h`, `dual`, `bow`, `crossbow`, `rifle`, `staff`, `wand`, `shield`,
`unarmed`, `tool`) → which clip set plays, `grip` (pos/rot at the handslot; identity if KayKit authored it so —
verified in M1), `grip_secondary` (2H hand IK), `tip`/`muzzle` socket, `sheath` socket, `scale_for_rig` (the `_large`
variants: `axe_1handed_large`, `blackknight_sword_large`…).

**Clip metadata** on `animset.clips[]`:
`category` (locomotion, combat_melee, combat_ranged, magic, react, death, idle, emote, tool, sit_lie, special, pose),
`loop`, `pose` (single frame), `natural_speed_mps`, `contacts` (L/R phase intervals), `events` (`footstep`, `hit`,
`release`, `cancel` (combo window), `spawn_fx`), `upper_ok`, `additive_ok`, `displacement` (curve, moving one-shots),
`excluded` (T-Pose). AVATR's §4.7 table is offered as the measured source.

**Also:** colour variant textures only if option (a) of §3 wins. (IBM equality: answered by ASSET, §2.)

**A4 status, finalised (M3, catalogue 41):**

| Item | Status | Used by AVATR |
|---|---|---|
| Character LODs (A4a) | ✅ rev 11–13: lod0 parts, lod1/lod2 merged, `_FLAGS` | per-instance mesh LOD, crowd |
| Region cells (A4b) | ✅ rev 14–18, all 39 | palette remap |
| Part slots | ✅ rev 20 (`part_slots`, `requires`) | part swaps (`?parts=1`) |
| Sockets | ✅ rev 20 / 29: `hand.*`, `back`, `hip.*`, `overhead`; all checked visually (catalogue 34 / 36). Catalogue 48: `head_top`, `chest` ✅ (checked by `socket-report.mjs`; head_top 4–8 cm high on 2 Large); `feet` ✅ on `root` since catalogue 49 (was `hips`, sank 5–16 cm with animation; `socket-report.mjs` on catalogue 71: feet 0.000 h on all 39) | attachments, sheaths, FX anchors |
| Held props (A4c) | ✅ rev 17–20: `weapon` block, grips verified, `hand_scale`, `sheath`, `sheath_rot` | attachments. **Open:** `grip_secondary` (only if Loïc adopts 2H hand IK, M4), `tip` / `muzzle` |
| Character arrays | ✅ rev 27: `texture_arrays`, `max_mip`, reader `loadCharacterArrays` | instanced default |
| Clip metadata | ✅ rev 26 + catalogue 46 / 48: `loop`, `contacts`, `natural_speed_mps`, `category`, `upper_ok`, `events` (footstep, hit, release, cancel), `excluded`, `additive_ok`, `displacement` | locomotion rate, phase sync; M4: stance sets, combos, dodge displacement |
| Mannequin stripping | not started (ASSET's own item) | none |

What AVATR still asks of ASSET, in order: clip `category` + `events` + `upper_ok` (M4 play scene: stance sets, combos);
`excluded` / `additive_ok` / `displacement` (M5); the three remaining sockets (with COMBT).

## 9. Project layout

```
demo/MMORPG/AVATR/
  .gitignore                    node_modules/ dist/ generated/ (before the first build)
  web/
    package.json                "@mmorpg/asset": "file:../../ASSET/reader-ts", "@mmorpg/rendr": "file:../../RENDR" (multi-draw core,
                                2026-11-07), Babylon 9.26.2, Vite 8.3.0, TS 6.0.3
    vite.config.ts              port 5331
    src/
      core/                     PURE (no Babylon): tracks, sampler, pose SoA, blend space, sync groups, layers + masks,
                                additive, inertial fades, requests + mixing, hit impulse, IK solvers, clip analysis → package core
      babylon/                  catalogue load, assembly (slots, parts, sockets, palette), track extraction, pose writer,
                                debug overlay
      crowd/                    atlas baker, crowd material plugin, thin-instance layer, native-skinned crowd, merge
      bench/                    test terrain, throwaway mover, cameras, input
      lab/                      scenes (§7), perf panel, URL state, recorder
      layer/                    S1 character layer (CharacterLayer, Hero): the package entry is src/index.ts
    test/                       vitest: core T1 (pure, < 2 s); clips T2 (all characters × clips against asset serve)
```

At refactor time: `core/` + `babylon/` + `crowd/` → `client/packages/avatr`; `lab/` + `bench/` → `client/apps/avatr-lab`.

## 10. Milestones

Each milestone ends with a short report to `mmo-main` (AC evidence, numbers, open points). Times on Loïc's 7950X, fps on
his GPU.

**Status legend:** ✅ done · 🔄 in progress · ⏸️ blocked (reason given). Kept current in the same change as the work.

"Pop rule" below = the max joint angular velocity during any entry, exit or fade ≤ 1.5× the max of the clips involved.

**Every perf AC is a scaling series** (Loïc), measured with `tools/perf-trace` (D17, D21): 1, 10, 50, 100 characters,
extended to 500, 1 000, 2 048 and to the 4 ms limit where the path allows (crowd). Each point: page CPU per frame
(gating pass, vsync on), GPU time (`--gpu-pass`, vsync off), missed vsyncs, draw calls and GL state changes
(`--state-pass`), triangles. Reported per path/tier as **slope (marginal cost per character) and intercept (fixed
overhead)**, never one absolute number. Bench rules:
- series always **mix models** (the lab cycles through the catalogue), never N clones of one character;
- **all N inside the frustum**: perf-trace `--visible-key visible` fails a step otherwise; culling is measured as its own
  labelled series;
- **fixed projected size per tier series**: orthographic bench camera sized so a reference character stands `px` pixels
  tall (`?px=150` for the near band), grid spacing fitted to N, camera recorded per step (`--record
  "window.__avatr.bench()"`);
- **fixed render size**: 1920×1080 at DPR 1 (`--size`, verified on the canvas buffer);
- machine idle per the pre-flight, or the run is not evidence.
- plus **one perspective scenario** per tier milestone (M3): a crowd street at the gameplay camera, characters spanning
  the near/mid/far bands, so the tier mix is also measured as players see it.

| # | Deliverable | Acceptance criteria (measurable) |
|---|---|---|
| **M0** Skeleton ✅<br>Lab, perf panel, URL state, D17 tool `perf-trace` | App on 5331, scene setup (RH + large world), perf panel, URL state, catalogue load, one character playing one clip by name through the pose core | `npm run build` + `vitest` clean; perf panel shows every §7 field; a shared URL restores character, clip and camera; `useRightHandedSystem` asserted before the first load |
| **M1** Assembly, clip validation, customisation (hero) ✅<br>39 characters (D19), 7 418 bindings clean, head pop 115 mm → 0.00025 mm, regions published (39) + remap, instanced path 0 extra draws for variety; gate 8/8 series (near-direct re-run in window #3) | Rotation-only retarget, gallery, parts by slot (lab table), weapons in handslots, region-colour remap + uniform scale on the hero path, variant options compared | **All 64 characters load**, draw calls/triangles/textures tabulated. **Clip check (automated, T2):** every character × every clip of its rig at 30 Hz ⇒ 0 NaN/Inf, 0 joints with \|det\| < 1e-4 or bone length off rest > 1 %, skinned-vertex AABB within 2× bind AABB; pose clips reported, not failed. **Head pop:** head–chest distance == character rest ± 1 mm during every clip on all 10 Large characters (before/after). **Facing** +Z (asymmetric check). §4.5 precondition measured. **Perf baseline series** (D17): near path 1/10/50/100 mixed characters, single clip each, slope + intercept. **Customisation:** 4 regions recoloured on 3 hand-masked characters, gradient kept (screenshots), scale 0.85–1.15 with feet on the ground (≤ 1 cm); remap vs texture variants: GPU memory and shader ms compared |
| **M2** Mixing 🔄<br>✅ request table, layers, masks, additives, hit impulse, interrupt/lock rules, phase-synced locomotion + strafe + orientation warp, look-at + point-at; 7 scenarios pass at 1/10/50 chars, k = 1/2/4, recorded. ✅ foot-slide AC (≤ 2 cm) **accepted by Loïc 2026-11-07, foot IK later** (speed limits not adopted: toggle kept in the viewer, off by default). Measured, fails: Medium forward 2–5 cm at matched speeds, sideways 12–18 cm, backwards above walk 0.5–1 m, Large 12–20 cm; playback-rate matching with measured natural speeds is not enough. It needs foot IK (M4 spike) or clip-limited speeds (no walk-strafe, no run-back in KayKit), so Loïc decided. Live viewer: lab `?loco=1&n=1` (speed / direction pad, presets at the rig's clip speeds, "speed limits" toggle = `Mixer.clampToClips`, rig switch, 10 cm floor grid, per-contact drift meter). Left: CPU vs N concurrent requests (1…6), Large retarget grade, gate CPU series (next gate window) | Locomotion blend space + sync + orientation warp; request table, layers, masks, additives, hit impulse, interrupt/stacking rules; **look-at + point-at**; clip analysis table (stopgap file); Medium→Large retarget trial | Locomotion: foot slide ≤ 2 cm per planted contact at 6 speeds × 8 directions. **Scripted scenarios, recorded:** (1) walk/run + hit from 4 directions, (2) run + upper attack + hit during the attack, (3) attack interrupted by a heavy hit, (4) hit spam 10/s for 3 s, (5) cast while strafing + look-at, (6) death interrupting everything, (7) point-at while walking. **Per scenario:** locomotion contacts unchanged ± 1 frame; pop rule on every entry/exit; additives return within 1° of base; no accumulation in (4) (summed delta ≤ cap, back to base ≤ 1° after); CPU µs per character with N concurrent requests (N = 1…6), every scenario run with **1, 10 and 50 characters mixing simultaneously**. **Gate (revised with mmo-main on the M1 gate evidence):** near tier = **15 characters within 1 ms CPU**, whole path (M1 measured 0.024–0.030 ms/char + 0.4–0.6 ms intercept: ~15–20 fit; at 150 px only ~80 characters fit on screen at all); everything else on mid/far tiers. The binding budget is SWG's in M3: 2 048 + hero ≤ 4 ms CPU, ≤ 60 draws + shadows. M2 adds the far tiers' update-every-k-frames lever and measures it. Look-at/point-at: no flip over a 360° orbit, aim error ≤ 2 cm. Retarget grade per borrowed Large clip |
| **M3** LOD + crowd ✅ decided (code review 2026-11-07, findings fixed: report; Loïc 2026-11-07: **option C (VAT from mid + additive hit slot) + shadow LOD 40 m + tier-based reception is the default**, lab default with `?tiers=`: `?vat=` / `?vathit=0` restore off / option A; ⏸️ Loïc: weak-GPU t)<br>✅ mesh LOD switch rule (error_m, t = 6 px desktop, 15 % hysteresis); ✅ per-instance mesh LOD on the instanced path (`?lodt=6`, `core/lod.ts`, tested); ✅ texture arrays (`?arrays=1`: program switches 35 → 10, texture binds 78 → 3, draws unchanged); ✅ multi-draw (53 → 3 calls, 101 → 6 with shadows; GPU 0.008 → 0.002 ms/char, CPU neutral, window #7): **arrays + multi-draw are the instanced default** when WEBGL_multi_draw exists, per-template is the fallback, `?arrays=0` / `?multidraw=0` force the older paths; ✅ animation tiers (`?tiers=`, decimation k by tier, procedural near/mid only); ✅ VAT far tier (`?vat=`, exact per-character bake, parity 0.18 % pixels, crossfade-only); **Allocation AC** (guard: `bash scripts/gate-m3.sh near-heap && node scripts/alloc-check.mjs`): near tier, 100 CPU-mixer characters, steady state ≤ **166.7 kB per frame** (= 10 MB/s at 60 fps; per frame so it does not depend on machine load, perf-trace 0.6.12 `heap.bytesPerFrame`) including Babylon, panel and harness garbage (measured 129 kB/frame = 7.7 MB/s after the M3 review, from 22 MB/s); the far/VAT path stays below it by construction; ✅ shadow LOD 40 m + tier-based reception + PCF low = lab default (street, window #5: CPU ≤ 4 ms, GPU 4.5–4.7 ms on the worst-case street; t for weak GPUs is with Loïc); ✅ crowd series, window #8: **SWG baseline met** (2 048 on VAT: CPU 2.53 ms, GPU 3.28 ms with shadows, 6 draws); p95 tail: allocation AC met; ✅ part swaps (`?parts=1`): design (b) multi-draw with one record per character holds 6 calls at 500 distinct combinations, +0.3 ms CPU against own templates; (a) 525 draws, 13.9 ms CPU (report; parity `scripts/partidx-check.mjs`) | Animation tiers (near/mid/far/VAT, parameters), mesh LOD (when ASSET LODs land), VAT path with region colours + scale, texture array (compressed) vs vertex-colour bake, crowd weapons, VAT mixing decision | **Series** per path (A skinned, B VAT, tiered): 1/10/50/100/500/1 000/2 048 and on to the 4 ms limit, slope + intercept. **SWG baseline:** 2 048 crowd + 1 hero at 60 fps, character frame time ≤ 4 ms (CPU and GPU separately), draws ≤ 60 + shadows; N pushed to 4 ms reported (stretch 5 000 @ 1.48 ms). **Curves:** ms vs N (CPU, GPU), shadows on/off. **Per tier:** cost per character and visual threshold distance (§6.2). **Variety:** ≥ 500 distinct customised characters (colours + scale, any mix of Medium characters) in one crowd batch with **no extra draw calls** vs uniform ones. Mixing on VAT: (a)/(b)/(c) measured, visual cost stated. Memory: atlas, texture array, buffers. No jitter at 10 km. **Variety ladder at N = 100** (same model ×100, 10×10, 50×2, 100 distinct per rig) on the direct and instanced paths: draws, state changes, CPU, GPU-pass; instanced draws ∝ distinct (mesh × LOD), never characters. **Part swaps**: N characters with randomised part combinations under designs (a) and (b), draws and CPU reported. One perspective street scenario |
| **M4** Bench + optional IK ✅ (foot IK spike ⏸️ later, Loïc)<br>✅ throwaway terrain + mover (src/bench/throwaway-*, tested); ✅ play scene drives the whole vocabulary (`play-check.mjs`); ✅ socket check, catalogue 48 (feet → root, done in catalogue 49); ✅ dodge root motion (catalogue 48 displacement); ✅ stance sets (`setStance`, cross-faded); ✅ combos (cancel windows, catalogue 46); ⏸️ foot IK spike (later, Loïc) | Test terrain, throwaway mover, play scene; **foot IK spike** (dev cost estimate + runtime cost + recording) → Loïc decides; 2H hand IK if cheap | Play scene drives all of M2's vocabulary from the keyboard; spike report delivered; if Loïc adopts foot IK: foot error ≤ 2 cm, pelvis jitter ≤ 1 cm/frame, pop rule |
| **S1** Character layer ✅ (slice 1, 2026-11-07)<br>`@mmorpg/avatr` (`src/index.ts`, `file:` dep): `CharacterLayer.create(scene, {catalogue | assetBase, shadows, tiers, vatFrom, shadowDist, recvTier, capacity})` (`catalogue` = the host's pre-loaded one, D26: the layer makes no fetch of its own), `preload(models)`, `createHero(model, colours)` → `hero.set(x, y, z, fx, fz, vx, vz, mode, flags)`, crowd `add` / `remove` / `set(id, …)` / `update(camera, dt)` / `stats()`, `appearance(seed)` (medium-rig catalogue order). API agreed with mmo-clint (CLINT §8). Option C by default; the hero is an instanced character pinned to the near tier (one code path, region colours); locomotion = velocity projected on facing (`core/drive.ts`, tested); jumps from MOTOR StepFlags (hero) or mode transitions (remotes); floating origin in 64 m cells (RENDR 0.1.3 `setOrigin` / `setBounds`); one layer per page (shared material state). Found and fixed: hidden template meshes left in the shadow casters made the light's auto-extend span to the world origin, so no shadows 15 km out. Role clips moved to `babylon/roles.ts` (lab and layer share them) | A package CLINT consumes; the lab stays the R8 page | `layer-check.mjs`: 200 remotes + hero at 15 km and at the origin, fixed dt, frame 240: every tier populated (21/49/75/56), VAT 180 + CPU 10 poses, 23 multi-draw calls, 0 errors; geometry identical (0.0000 % of pixels over 64/255; shading 0.61 % over 8/255 from the lab's environment probe at 15 km, not the layer). Lab regressions green: vat (0.185 %), multidraw, vskin, street, partidx, play, mix-metrics; vitest 78/78, RENDR 15/15 + lab-check |
| **M5** Report ✅<br>✅ report.md summary (2026-11-07): fidelity verdict, prototypes.md §4 acceptance table with evidence, gaps (clip set, rig, assets, retargeting), what the real module needs; ✅ A4 finalised (catalogue 49); ✅ vocabulary contract (§4.3, every row implemented) | `report.md` + `img/` | All of [prototypes.md §4](../0MAIN/prototypes.md) acceptance + the priorities above: gallery, clip check, mixing recordings with artefact notes, LOD cost/threshold curves, crowd vs SWG, fidelity verdict, gaps (missing clips per rig, rig limits, retargeting needs if packs are mixed), A4 finalised, request vocabulary as AVATR's contract |

Order rationale: M1 freezes the pose core and the retarget rule; M2 builds mixing on it, because it is the absolute
priority and everything later (tiers, VAT bake) must preserve it; the crowd comes after so the atlas bakes final poses
and the tier rules know what mixing costs; the bench and foot IK last, as nice-to-haves.

## 11. Open points

1. ~~Own pose core~~ **Decided:** own core, with the one-writer guard and the 1 ms full-path gate in M2 (§4.1).
2. ~~Head-pop fix~~ **Done (M1):** the rotation-only precondition failed; translation-delta retarget (§4.5), measured.
   ASSET does not rebase heads.
3. ~~Clip metadata stopgap~~ **Decided:** allowed under the one-source rule of §4.7.
4. **Large characters' clip poverty** (34 vs 119). If Medium→Large retarget fails M2's grade, Large characters stay
   mob-only (walk, run, melee, hit, death) or need new clips (outside KayKit).
5. **Colour variants (§3):** ASSET texture bake vs shader palette remap, decided by M1 numbers, GPU memory included.
6. **No neck, finger or twist joints** (23-joint rig): look-at bends at the chest/head joint, hands cannot grip
   differently per weapon, forearms candy-wrap on large twists. Reported as rig limits; no faked twist bones.

7. **Region masks before A4.** M1 needs masks for 3 characters to measure the remap; the lab hand-authors them as a
   second declared STOPGAP file (same one-source rule as §4.7), delivered to ASSET as a curation input. **Closed:**
   ASSET format revision 14 publishes `regions` on all 32 curated characters (AVATR's labels); the lab reads them and the
   stopgap file is deleted.
8. **Customised-crowd AC lands in M3, not M1/M2:** it needs the VAT batch. M1 proves the remap and scale on the hero
   path with the same material plugin.

A4 status: queued by `mmo-main` at `mmo-asset` behind tree LODs, rocks/bushes, impostors and DUNGN A3; character LODs
to be raised to the top of A4. M0–M2 need only the `clips.json` path (and region masks, point 7). IBM equality: answered.
