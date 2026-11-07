# MOTOR — brief (movement & collision)

**Date:** 2026-11-07 · **Author:** `mmo-main` · **Status:** brief for the `mmo-motor` session (Loïc's go 2026-11-07)
**Module:** L2 rules, wave 2 ([module map §3, §5](README.md)). Lib (C#) + TS package + shared golden vectors.

> MOTOR is the kinematic character controller and the collision queries behind it, run **identically** on the server
> (authority) and the client (prediction). It is the first module of the walkable world: PATHS, SHARD, BOTRS and CLINT
> all wait on it, and it is the first consumer that proves the prototypes' collision data (TERRA chunks, ASSET
> colliders, DUNGN layouts) before they harden.

## 1. Binding decisions (read them in [decisions.md](decisions.md) before designing)

| | What it means for MOTOR |
|---|---|
| D4 | Positions stored float32, computed in double, rounded to float32 **once per step**, identically in C# and TS. Only `+ − × / sqrt` in twinned code: **no `Math.Sin/Cos/Pow/Atan2`**; directions and yaws travel as unit vectors |
| D7 | Collision on client and server from the **same baked bytes**: TERRA heights + diagonal bit + hole bit (+ water posts + wet bit for swim). Collision surface = the rendered faceted triangles. Clamp `y ≥ h(x,z)` every step, sample along the swept path |
| D8 | Fixed step = the server tick; the client replays unacknowledged inputs. Proof = shared golden vectors run by both suites + a bot soak with no ground penetration |
| D12, D16 | Right-handed, +Y up, East = +X, North = −Z. **MOTOR fixes the heading convention** (D16 left it open): one documented convention, tested with asymmetric 3-4-5 data in both languages |
| D15 | KayKit 1:1. The Medium character is 2.20 m (bind pose); gameplay constants (speeds, step, slope, capsule) are defined against it |
| D11 (open) | Twin vs C# → WASM. R4 allows the twin; give a recommendation with evidence in M0 (see §5) |
| R2, R4, R5, R7, R9 | Pure library, thin adapters; the only allowed C#/TS twin; no mutable statics; test tiers with budgets; time and `dt` are parameters |

## 2. Inputs (interfaces owned by MOTOR, adapters over the producers' readers; never re-decode a format yourself, R3)

- **Terrain**: TERRA chunk bytes, `chunks/<cx>_<cz>.bin` ([TERRA README §4.2](../TERRA/README.md)), with heights,
  diagonal bit, holes, water posts and wet bit. Through TERRA's own C# codec and TS bundle reader. Chunk revisions exist
  since DYNTR (flatten stamps re-bake chunks): a revision change is a chunk reload, nothing special.
- **Colliders**: ASSET catalogue ([ASSET_FORMAT §5.6](../../../ASSET/ASSET_FORMAT.md) + rev 55
  [OBB](../ASSET/11-obb-colliders.md)):
  - shapes `box`, `ramp`, `obb` (axis as a unit vector, quarter turns exact), with `colliders_aabb` as the fallback;
  - roles `floor` (walk surfaces), `wall`, `obstacle`, `door` (present when closed, removed when open);
  - the **walk contract**: surfaces meet within 0.2 m, sills ≤ 0.4 m, stairs are ramps through the nosings. MOTOR
    defines the real step-up and slope and tells ASSET if the contract must change.
- **Placed instances**: TERRA chunk instances (asset, position, yaw u16, scale) and DUNGN bundle placements (tiles +
  props + door states). DUNGN is paused: use its generator/CLI read-only to produce dungeons; any DUNGN change goes
  through `mmo-main`.

## 3. Scope

**In:** capsule controller (walk, run, strafe, back, turn), per-direction max speeds (parameters; Loïc accepted foot
slide for now, so no clamp to the clips' speeds by default), acceleration/deceleration, gravity, jump, fall, step-up,
slope limit, ground clamp on the facets, swept collision with slide along walls (boxes, ramps, OBBs), doors by state,
water depth → wade/swim, a fast mount, seam crossing, holes. Queries: ground height and normal at (x, z), capsule sweep,
overlap, and a walkability probe for PATHS.

**Out:** networking and reconciliation plumbing (NETWK/SHARD; MOTOR only guarantees determinism and replayability),
animation and foot IK (AVATR), pathfinding (PATHS), NPC steering (MINDS), physics of props.

## 4. Performance targets (to confirm in M0)

- Server, C#: ≤ 1 µs median per mover step in open terrain, ≤ 5 µs in a dense dungeon room (7950X, one thread), a
  scaling series 1 → 2 048 movers; **zero allocation per step**.
- Client, TS: hero + a few predicted movers ≤ 0.1 ms per frame; zero allocation per step (AVATR's GC lesson).
- Data: no per-step decoding; chunk and collider data are indexed once per load.

## 5. Milestones (README in `doc/design/MOTOR/README.md`, list kept ✅/🔄/⏸️ in the same change as the work)

| | Content | Acceptance |
|---|---|---|
| **M0** Design | Design doc + public API (C# and TS); capsule size, step-up, slope, speeds proposed against D15; heading convention; collision algorithm (swept capsule vs heightfield triangles and boxes/ramps/OBBs, iteration cap); **D11 recommendation**: twin cost vs WASM (bundle size, startup, interop per step), measured on a tiny spike if needed | `mmo-main` approves before code |
| **M1** Terrain | Heightfield sampler from chunk bytes in both languages; ground clamp, slope limit, step on facets, seams, holes | Sampler = TERRA's collision triangles ≤ 1 mm (TERRA already has this check: reuse it); golden vectors walk / slope / seam / hole **byte-identical** C# vs TS (float32 positions after every step, ≥ 10 000 steps each) |
| **M2** Colliders | Boxes, ramps, OBBs with roles; doors by state; slide along walls; stairs and sills per the walk contract | Golden vectors stair, sill, diagonal wall slide (no snag), door open/closed, OBB, byte-identical C# vs TS; no tunnelling at the fast-mount speed |
| **M3** Movement set | Jump, fall, water wade/swim from the water posts, fast mount, per-direction speeds, acceleration | Golden vectors for each; replay test: the same input stream from any snapshot reproduces the same positions (D8) |
| **M4** Proof | Lab page (R8): walk a TERRA world and a DUNGN dungeon with debug draw of the capsule, contacts and colliders. **Bot soak**: N wanderers over 16 km + 100 generated dungeons, fast sim | Soak at 2 048 movers × 1 h of sim: 0 steps with the feet > 1 mm under the surface, 0 inside a wall/obstacle/closed door beyond 1 mm, stuck rate reported with locations. **Cross-check DUNGN**: cells DUNGN's walk flood marks walkable vs cells the mover reaches, disagreements listed (each one is a bug on one side). Perf series per §4 |
| **M5** Report | Verdict, numbers, gaps; one high-effort review at the end, findings fixed | — |

## 6. Working rules

- Folder `demo/MMORPG/MOTOR/` (`Mmorpg.Motor`, `Mmorpg.Motor.Tests`, TS package, `golden/`), doc
  `doc/design/MOTOR/README.md`. Write only in your folders; `0MAIN/` is `mmo-main`'s.
- Asks to TERRA, ASSET or DUNGN: a short spec to the owner with `mmo-main` in copy. DUNGN and AVATR are paused, so
  their asks go through `mmo-main`.
- Perf: CPU series in C# run outside windows (D22); client perf per D17 only inside a window from `mmo-main`.
- Commits only on Loïc's go. No pushes.
- **Token budget:** Loïc is cutting spend. Plan before code, one review at M5 (not per step), no exploratory series
  beyond the ACs, short reports.
