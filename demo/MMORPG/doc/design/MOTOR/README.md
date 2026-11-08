# MOTOR — movement & collision

**Owner:** `mmo-motor` — session link pending · **Status:** M0–M5 done 2026-11-07 (uncommitted, awaiting Loïc) · **Date:** 2026-11-07
**Brief:** [0MAIN/motor-brief.md](../0MAIN/motor-brief.md) · decisions D4, D7, D8, D11, D12, D15, D16, D17, D22

MOTOR is the kinematic character controller and its collision queries, run **bit-identically** in C# (server
authority, bots) and TS (client prediction). This is the only C#/TS twin (R4), and shared golden vectors pin it.

## Milestones

| | Content | Status |
|---|---|---|
| M0 | This design: constants, heading convention, algorithm, public API, D11 recommendation | ✅ approved 2026-11-07 (D11: twin, no WASM spike) |
| M1 | Terrain: sampler, ground clamp, slope, seams, holes; golden vectors | ✅ 2026-11-07: 5 vectors × 10 000 steps byte-identical C# = TS (walk, seam, slope, ramp, hole); sampler = TERRA triangles, worst 0 mm over 100 000 points (≤ 1 mm AC); worst feet under terrain 0.17 mm; 0 segment-cap hits; 0 B allocated per C# step. C# suite 12 tests / 89 ms, TS 9 tests / 0.3 s |
| M2 | Colliders: box / OBB / cylinder / ramp, roles, doors, slide, stairs and sills | ✅ 2026-11-07: 7 new vectors × 10 000 steps byte-identical C# = TS (stair, door-closed with its sills, door-open, wallslide on the diagonal OBB wall, props at TERRA yaws/scales, rotated = quarter-turned doorway + wall, mount at 14 m/s). Real ASSET colliders (catalogue 69). Per step: the body never more than 1 mm inside a blocking solid; 0 crossings of the closed door, 71 of the open one; wall-contact speed 2.3 m/s on the diagonal wall (no snag); 0 slide-cap hits. Yaw table golden over 65 536 u16 yaws = C#. M1 vectors unchanged. C# 24 tests / 0.28 s, TS 20 / ~1 s |
| M3 | Movement set: jump, fall, wade / swim, mount, per-direction speeds, replay test | ✅ 2026-11-07: 3 new vectors byte-identical C# = TS (lake: 9 510 swim / 235 wade steps; mounted on terra-hills and on the kit: 2 498 / 3 085 steps above 8 m/s, 40° slope limit). Jump and fall are in every vector (100–160 jumps and landings each; stairs' 4 m landing, the hole). Replay: from snapshots every 997 steps over 2 000 steps, 5 vectors (walk, stair, lake, mounted-kit, hole), 0 diverging bytes in both suites. All M1/M2 vectors unchanged. C# 32 tests / 0.5 s, TS 28 / 0.8 s |
| M4 | Proof: lab page, bot soak, DUNGN flood cross-check, perf series | ✅ 2026-11-07, see §10. Terrain soak 2 048 × 1 h: 0 under terrain, 2 steps ≤ 1.06 mm inside a solid. Dungeon soak: 7 headroom cases. Cross-check: disagreements listed. Perf: one quick run (Loïc: features first), 333 ns / 1.68 µs. Lab: 5 worlds load, 0 console errors |
| M5 | Report and the single high-effort review | ✅ 2026-11-07, §11: review findings fixed (0 C#/TS divergences found); verdict YES |

## 1. Gameplay constants (against D15: Medium character 2.20 m bind pose)

All are fields of `MotorParams`: tuning never edits code. The defaults are the proposal.

| Constant | Default | Why |
|---|---|---|
| Body | **upright cylinder**, radius 0.35 m, height 1.90 m | Colliders are upright (boxes, OBBs about +Y, cylinders), so an upright cylinder reduces every contact to exact 2D maths plus a y-interval test. That is cheap and deterministic. Radius = DUNGN's `BodyRadiusM`. Height < 2.0 m, so the body passes under lintels (ASSET §5.6: the space under a ≥ 2 m lintel is free). The chibi head pokes 0.3 m above the body, which is visual only. **Known visual limit (accepted by `mmo-main`):** 25 curated families have overhead clearance between 1.90 and 2.2 m, where the head clips by ≤ 0.17 m. Dungeon `wall_arched` (passage underside 2.11 m), wall_cracked/broken, pillar_decorated, wall_inset_shelves ×3, the underside of stairs_wood, and the eaves of 11 Hex buildings. A 2.2 m body would make the arch and the space under the stair impassable |
| Step-up | 0.45 m | Covers sills (≤ 0.4 m) and walk joints (≤ 0.2 m) with margin. ASSET's assumption (≥ 0.25 m) holds, so **no contract change** |
| Step-down snap | 0.45 m | Keeps the body glued to stair ramps and facets going down. Beyond the snap distance it falls |
| Slope limit | 45° (normal `ny ≥ 0.70710678`) | The same limit as ASSET's riser rule (> 45° is a wall). Steeper terrain facets are walls: the body slides off them |
| Walk / run forward | 2.5 / 6.0 m/s | Parameters. Loïc accepted foot slide, so the speeds are not clamped to the clips |
| Strafe / back | 4.5 / 2.5 m/s (run); walk ×0.5 | Per-direction maximum: an elliptical blend of the forward and strafe axes, normalised with `sqrt` |
| Accel / decel | 30 / 40 m/s² on ground, 5 m/s² in air | Responsive. Air control is small |
| Gravity | 20 m/s² | Game feel (chibi) |
| Jump | 1.1 m apex (v₀ = √(2 g h)) | Clears a 1 m crate. Computed once at init |
| Wade / swim | wade at depth > 0.6 m (×0.6 speed); swim at depth > 1.3 m | Swimming holds the feet at `water − 1.3 m` (chest at the surface), at 3.0 m/s |
| Mount | 14 m/s forward, 0.45 m step-up, 40° slope | 0.47 m per step at 30 Hz. The swept test makes tunnelling impossible regardless of speed |
| Step `dt` | the server tick, a parameter. Golden vectors at **1/30 s** | D8. `dt` is a parameter (R9). Golden vectors are pinned to one value |
| Skin | 1 mm | Contact gap kept after a sweep, so the next sweep starts outside |
| Slide iterations | 4, then stop | Iteration cap. Remaining motion is dropped and counted (a soak metric) |

## 2. Heading convention (closes D16's open point)

- **Facing is a unit vector `(fx, fz)` in the world XZ plane.** No angle exists in twinned code (D4).
  `facing (0, −1)` = North (−Z), `(1, 0)` = East (+X).
- **Right vector:** `r = (−fz, fx)`. For North, `r = (1, 0)` = East.
- **Move input → world:** `d = forward · f + strafe · r`.
- **Yaw `ψ` (only where an angle exists: asset placement, rendering):** a right-handed rotation about +Y, positive =
  counter-clockwise seen from above. `ψ` turns local `(x, z)` into `(x cos ψ + z sin ψ, −x sin ψ + z cos ψ)`. This is
  the glTF sense, and the same as ASSET's OBB note (+45° maps +x to (0.707, −0.707)) and TERRA's instance `yaw u16`
  (`ψ = yaw · 2π / 65536`).
  - Facing for yaw `ψ`: `f = (−sin ψ, −cos ψ)`. ψ = 0 faces North, the same as the Babylon camera at yaw 0 (D12).
  - A glTF asset whose front is local +Z (the glTF convention; **to verify on KayKit characters with AVATR**) faces
    `f` when placed at `ψ_model = ψ_f + π`.
- **Asymmetric 3-4-5 test (both languages, D12):**
  - `f = (0.6, −0.8)` ⇒ `r = (0.8, 0.6)`.
  - Input forward 4, strafe 3 ⇒ `d = (4.8, −1.4)`, `|d| = 5`.
  - `yaw u16 = 16384` (90°) ⇒ local +x → world (0, −1), and `f = (−1, 0)`, which is West.
- **Angles → vectors at load time:** placement yaws (`u16`) become axes once per load. TERRA's `DetMath.SinCos`
  (Cody–Waite + polynomial, using only `+ − × / floor`) is twinned into MOTOR (C# + TS). Its output is pinned by a
  golden file covering all 65 536 `u16` yaws, checked byte-for-byte in both suites. Quarter turns (DUNGN `rot`) are
  exact swaps.

## 3. Collision model

### 3.1 Static world: `MotorWorld`

Built at load, then read-only during steps. No decoding happens per step.

- **Terrain:** per loaded chunk, a view of heights (f32 world y), diagonal bits, hole bits, water posts and wet bits,
  plus the double chunk origin. Chunk lookup is `floor((x − worldOrigin) / chunkSize)` into a dense chunk table. A
  chunk revision (DYNTR) is a remove plus an add.
- **Colliders:** every placed collider (TERRA instances, DUNGN pieces) is transformed once into a flat SoA set.
  - Forms: **OBB** (centre xz, half xz, axis `(ax, az)`, y-range; an AABB is axis (1, 0)), **cylinder** (centre xz,
    radius, y-range), **ramp** (from, to, width), **floor box top** (an OBB whose top is walkable).
  - Each entry carries a role, a door id (or none), and its source (instance, collider index) for debugging.
- **Broadphase:** a uniform grid of 4 m cells (= terrain cells), a CSR index list per cell, built per chunk or per
  dungeon. A step tests only the cells under the swept body's AABB. A collider spanning cells is returned once per
  cell: duplicates are allowed because every consumer is idempotent (no shared stamp array, so steps are thread-safe).
- **Doors:** a `door` collider blocks when its door id is closed in the door-state bitset passed to the step (owned by
  the caller: SHARD replicates it).
- **Fallback (OBB rule 3):** MOTOR reads `obb` natively, so it uses `colliders`. A shape it cannot handle makes the
  load fail. It never skips the collider.

### 3.2 Terrain surface (D7)

- `h(x, z)` is the exact facet plane of the cell's stored triangle, per TERRA's convention (`cell-triangles.ts`:
  bit clear ⇒ diagonal (0,0)-(1,1); bit set ⇒ (1,0)-(0,1)). It is evaluated in chunk-local double from f32 posts.
- **The clamp point is the body's foot centre** (`y ≥ h(x, z)`). It is evaluated at every crossing of a cell edge or
  diagonal along the step's horizontal path (exact 2D DDA over the 4 m grid and diagonals), so a step over a ridge can't
  cut through it.
- **Steep facets (normal `ny < slopeLimit`) act as walls:**
  - the uphill horizontal component of the motion is removed (slide along the facet's level line);
  - gravity slides the body down;
  - that is a ground contact, not a wall sweep, so no capsule-vs-triangle code is needed.
- **Holes:** a cell whose hole bit is set has no terrain surface. Only colliders (cave pieces) support the body there.
  Below a configurable kill depth the body is flagged `Fell`.
- **Hole rims (M1):** an airborne body more than step-up below the surface of the cell it is entering is blocked there.
  A body that fell into a hole stays in it, and the clamp never lifts it up through the terrain.
- **Exact traversal (M1):** cell-border crossings snap the coordinate exactly onto the border. A point within
  `DiagonalEps` (1e-9 cell, 4 nm) of a diagonal counts as on it, and the direction of travel picks the triangle. Without
  these, a rounded crossing point stalled the mover (segment-cap hits in the first runs).
- **Seams:** chunk-local evaluation uses the neighbour's posts beyond the border. TERRA guarantees bit-identical border
  posts, so `h` is continuous across seams and the golden vector checks it.

### 3.3 Colliders vs body

The body is an upright cylinder, so each contact is a 2D test plus a y-interval test:

- **Blocks when** the collider's y-range overlaps `[feet + stepUp, feet + height]` on the first pass. Anything lower is
  step-up or ground.
- **2D sweep:** a circle (radius r) against the Minkowski sum of the collider footprint.
  - OBB: transform into the box frame using only `+ − ×`, then segment vs rounded rectangle (slabs + 4 corner circles).
  - Cylinder: segment vs circle (r₁ + r₂).
  - The time of impact is analytic (one `sqrt` at most). The contact normal is that of the face or corner.
- **Walk surfaces:**
  - ground height = the max over terrain `h`, floor-box tops, and ramp surfaces under the foot centre that lie within
    `[feet − snap, feet + stepUp]`;
  - a ramp's surface is linear along `from → to`, clipped to its width;
  - a floor box whose top is above `feet + stepUp` is a wall.

**As built (M2):**
- **Step-up is the band.** No separate up / forward / down pass. Solids lower than `feet + stepUp` never block. After the
  move, the support query lifts the feet onto the highest top or ramp under the foot centre that is ≤ `feet + stepUp`.
  Sills (0.375 m) and stair treads are walked this way.
- **Support = foot centre**, the same model as the terrain clamp. It is the max of the terrain `h`, solid tops
  (footprint contains the centre) and ramp surfaces.
  - A grounded body snaps down to supports within `SnapDown`.
  - An airborne body lands on a support it passed this step, if it started no more than step-up below it.
- **Ceiling:** a rising head stops 1 mm (skin) under the lowest underside it rose into. The skin is needed: float32
  rounding of y otherwise put the head ~1e-8 m inside, which a strict check counts as full horizontal depth.
- **Depenetration** runs at the start and at the end of each step (up to 4 passes, push = depth + skin; still inside ⇒ the step's move is undone, `Wedged`). A door that closes
  on a body pushes it out.
- **Doors:** `doorsOpen` is a bitset of open door ids, so an empty set means every door is closed, which is the safe
  default. This replaces the `doorsClosed` of §4's earlier sketch.
- **Broadphase:** sub-cells of one terrain cell (4 m; 16 m overflowed in dense dungeons), with a CSR index per chunk-sized block. A step gathers ≤ 1 024
  candidates (overflow throws, never a silent miss). Duplicates are allowed because every consumer is idempotent.
- **Collider-only realms** (dungeons): `MotorWorld(..., terrain: false)` makes every cell a hole, so only colliders
  support movers.

**As built (M3):**
- **Water** comes from TERRA's water posts and wet bits, over the same triangle as the ground.
  - Wading: grounded, and water above the feet > `WadeDepth` (0.6 m) ⇒ every speed × `WadeFactor` (0.6).
  - Swimming (`MoveMode.Swim`): entered where water − ground > `SwimDepth` (1.3 m) once the feet reach `water − SwimDepth`.
    The swimmer is held there at `SwimRise` (2 m/s) with no gravity and no jump, at `SwimSpeed` (3 m/s) in every
    direction.
  - Leaving: the terrain clamp lands the swimmer where the bed rises above its feet, and it stays swimming while still
    deep. This hysteresis avoids flicker from float32 rounding at the surface.
- **Mount** is the persistent flag `MoverFlags.Mounted`, set by gameplay, not by input. It brings speeds of 14 / 5 / 4 m/s
  (forward / strafe / back) and a 40° slope limit. Step-up and body stay the same.
- **Per-direction speeds and acceleration** are unchanged from M1, now selected by mode: swim, mount, run.

### 3.4 Step algorithm (one call = one tick)

```
1. Intent: facing ← input facing (normalised, sqrt). Desired horizontal velocity from axes × per-direction max speed
   (mode: walk / run / swim / mount). Accelerate the current horizontal velocity toward it (accel/decel caps).
2. Vertical: grounded + jump ⇒ vy = v0; airborne ⇒ vy −= g·dt; swim ⇒ buoyancy toward the swim depth.
3. Move (collide-and-slide, ≤ 4 iterations):
     sweep the body's horizontal displacement against the candidate colliders → TOI, normal
     advance to TOI − skin; project the remainder onto the contact plane; repeat.
     Solids under feet + stepUp never block (the band): step-up is the support query of step 4, no separate pass.
4. Vertical resolve: apply vy·dt; ground height (terrain + floors + ramps) along the path (§3.2); if feet < ground
   ⇒ feet = ground, vy = 0, grounded. Grounded last step and the ground within the snap distance below ⇒ snap down.
   Ceiling: a collider bottom inside the body's top ⇒ clip and vy = min(vy, 0).
5. Water: depth = water(x, z) − h(x, z) where the wet bit is set ⇒ mode wade / swim.
6. Round: position, velocity and facing ← float32 (C# `(float)`, TS `Math.fround`), once (D4).
```

**State is entirely float32 plus small enums** (`MoverState`, below). A snapshot therefore replays exactly (D8): no
hidden double state survives a step. Contacts are recomputed every step, never stored.

### 3.5 Determinism rules (the twin's contract)

- Only `+ − × / sqrt`, `floor`, comparisons and integer ops. No `Math.Min/Max` on values that can be NaN (inputs are
  sanitised first: a non-finite input ⇒ the zero input).
- No FMA: RyuJIT does not contract (D4). C# code uses explicit temporaries, never `MathF`, never `Vector*` SIMD in the
  twinned path.
- Collider iteration order = SoA index order, which is identical on both sides (same build order from the same bytes).
- Constants derived from parameters (v₀, `slope cos`) are computed once at init with the same operations.
- Every golden vector compares **bytes of float32 state after every step**.

## 4. Public API (R10: kept equal to the code)

**Implemented as of M1:**
- `MotorWorld(originX, originZ, spacingM, cellsPerChunk, chunksX, chunksZ)`, `AddTerrainChunk` / `RemoveTerrainChunk`,
  and `GroundAt(x, z, out y, out nx, out ny, out nz)`;
- `Motor.Step(world, in p, ref s, in input)` → `StepResult`, plus `MotorParams`, `MoveInput`, `MoverState`, `MoveButtons`,
  `MoveMode` (Ground, Air), `MoverFlags` (Fell) and `StepFlags`;
- TS: the same, in camelCase (`step(world, p, s, input, r)` mutates `s` and `r`);
- Sources: `TerraSource.View` / `AddChunk` / `LoadFixture` and their TS counterparts.

**Added in M2:**
- `LocalCollider`, `PlacedCollider`, `ColliderShape`, `ColliderRole`, `Placement.Place`;
- `DetMath.SinCos` / `YawU16` / `QuarterTurn`;
- `MotorWorld.AddColliders` / `RemoveColliders` and the `terrain` constructor flag;
- `Motor.Step(..., ReadOnlySpan<uint> doorsOpen)`;
- `StepFlags` HitWall, Depenetrated, SlideCap, Ceiling;
- Sources: `AssetSource.ToLocal(ColliderInfo[])`, and fixture `assets` + `placements`.

**Added in M3:** `MoveMode.Swim`, `MoverFlags.Mounted`, `MotorParams` Swim* / Wade* / Mount*, and `StepFlags` Wading / Swimming.

**Planned (M4, for PATHS):** the `MotorQuery` sweep / overlap / probe calls. The
target shape is below.


C# (`Mmorpg.Motor`, no references besides the BCL). TS (`@mmorpg/motor`, the same names in camelCase).

**The block below is the M0 target sketch, kept for history; it is stale.** The implemented API is the list above:
`MotorWorld(originX, originZ, spacingM, cellsPerChunk, chunksX, chunksZ[, terrain])`, `Motor.Step(..., ReadOnlySpan<uint>
doorsOpen)`. The `MotorQuery` calls are not built yet (PATHS will ask for them).

```csharp
public sealed class MotorWorld                       // static collision set, one per realm (continent or dungeon)
{
    public MotorWorld(double originX, double originZ, double chunkSizeM, double spacingM, int cellsPerChunk);
    public void AddTerrainChunk(int cx, int cz, in TerrainChunkView chunk);   // MOTOR-owned view (arrays + origin)
    public void RemoveTerrainChunk(int cx, int cz);
    public int AddColliders(ReadOnlySpan<PlacedCollider> colliders);          // returns a group id (per chunk/dungeon)
    public void RemoveColliders(int group);
}

public struct MotorParams { /* §1 constants; dt; Validate() */ }

public struct MoveInput  { public sbyte Forward, Strafe; public MoveButtons Buttons; public float Fx, Fz; }
public struct MoverState { public float X, Y, Z, Vx, Vy, Vz, Fx, Fz; public MoveMode Mode; public MoverFlags Flags; }

public static class Motor
{
    public static StepResult Step(MotorWorld world, in MotorParams p, ref MoverState s, in MoveInput input,
        ReadOnlySpan<ulong> doorsClosed);                                       // zero allocation
}

public static class MotorQuery
{
    public static bool GroundAt(MotorWorld w, double x, double z, double yHint, out double y, out float nx, out float ny, out float nz);
    public static bool Sweep(MotorWorld w, in MotorParams p, double x, double y, double z, double dx, double dz,
        ReadOnlySpan<ulong> doorsClosed, out SweepHit hit);
    public static bool Overlaps(MotorWorld w, in MotorParams p, double x, double y, double z, ReadOnlySpan<ulong> doorsClosed);
    public static Walkability Probe(MotorWorld w, in MotorParams p, double x, double y, double z,
        ReadOnlySpan<ulong> doorsClosed);                                      // for PATHS
}
```

- **Producer formats stay out of the core (R3, §5 deps):** `TerrainChunkView` and `PlacedCollider` are MOTOR's own
  types.
- Thin adapters (`TERRA ChunkData → TerrainChunkView`, `ASSET ColliderInfo + instance → PlacedCollider`,
  `DUNGN tiles → PlacedCollider`) live in a separate **`Mmorpg.Motor.Sources`** project (C#) and `@mmorpg/motor/sources`
  (TS), referenced by SHARD, BOTRS, the lab and the tests, never by the core. **Ask to `mmo-main`:** allow
  `Mmorpg.Motor.Sources → TERRA, ASSET, DUNGN readers` in the deps table / `check-deps.py`.
- `StepResult` reports flags (grounded, hit wall, stepped, slide-cap reached, fell) and a contact count, for the soak
  and the lab.

## 5. Tests and golden vectors

- **T1 C#** (NUnit, `Mmorpg.Motor.Tests`, < 2 s) and **T1 TS** (vitest), running the **same** `golden/` files.
- **Golden vector:** `golden/vectors/<name>.json` holds the fixture, start, centre, radius, steps and seed. No input
  stream is stored. A scripted random walker regenerates the inputs in both suites; it is twinned and uses integer-only
  xorshift32.
- The expected result is a sha256 over the 36-byte state record of every step (8 float32 + mode + flags), plus one
  checkpoint record every 1 000 steps, which locates the first divergence.
- C# writes the expected values (`MOTOR_GOLDEN_WRITE=1 dotnet test`), and both suites assert them.
- Each vector also asserts that it exercises its feature (steep slides, seam crossings, falls) and checks the feet
  ≤ 1 mm under the terrain.
- **Fixtures:**
  - `synthetic`: 2 hand-built chunks, encoded by TERRA's codec: a 53° cone, a 31° ramp across the seam up to a
    plateau with an 80° cliff, and a 3 × 3-cell hole;
  - `terra-hills`: the 2 × 2 block with the largest height range (554 m) of a 2 km TERRA world, seed 1, chunk schema 3.
    Its bytes come from `BundleWriter`, at 69–97 KB per chunk;
  - both are written by the explicit `FixtureBuilder` tests;
  - one generated DUNGN bundle;
  - a collider set from ASSET catalogue 69 (diagonal wall OBB, stairs, sills, doors).
- **M1 sampler check:** reuse TERRA's collision-triangle check (`patch-parity` / reference mesh): MOTOR's `h` = TERRA's
  triangles within 1 mm.

## 6. Performance (brief §4 confirmed)

- **Targets:**
  - C#: ≤ 1 µs median per step in open terrain;
  - ≤ 5 µs in a dense dungeon room;
  - series 1 → 2 048 movers, 0 bytes allocated per step (`GC.GetAllocatedBytesForCurrentThread` in a test).
  - TS: ≤ 0.1 ms per frame for the hero + 8 predicted movers, zero allocation (no closures or temporary objects in
    `step`; state objects are reused).
- **Why open terrain fits 1 µs:** one chunk lookup, 1–4 facet evaluations, and 1–2 broadphase cells, most of them
  empty.
- **Dungeon room:** ~20–40 candidate colliders × a few hundred ns of slab tests.
- **Method:** C# series run outside windows (D22). TS perf runs only inside a window from `mmo-main` (D17).

## 7. D11 recommendation: **twin (C# + TS), not C# → WASM**

| | Twin | C# → WASM (.NET browser-wasm) |
|---|---|---|
| Code | ~1.5 K lines of TS mirroring ~1.5 K lines of C# (estimate) | One source |
| Client bytes | ~15–25 KB minified | .NET runtime + assemblies: **~2–3 MB brotli** for a trimmed app (public reports, **unmeasured here**). NativeAOT-LLVM for wasm, which would be smaller, is still experimental |
| Startup | none (part of the bundle) | runtime download + init, **~0.2–0.5 s** (public reports, unmeasured) |
| Per-step interop | none | JS ↔ .NET call per step (`[JSExport]`): small for a few movers, but every input, state and door bitset crosses a marshalling boundary |
| Memory | none extra | a second GC heap in the page (AVATR's GC lesson) |
| Determinism proof | golden vectors (D8 requires them anyway) | the same golden vectors are still needed (D8) |
| Toolchain | Vite, already in use | a .NET wasm build in the client pipeline |

- **Why the twin wins:** D8 already requires shared golden vectors, so WASM's main benefit (no duplicated code) does
  not remove the proof cost. It only removes ~1.5 K TS lines.
- **What WASM would cost:** megabytes of runtime, startup and a second heap, for 2–8 movers per frame.
- **The twin's main risk** is drift on a rarely-exercised branch. Mitigations:
  - golden vectors per feature (brief ACs);
  - the bot soak that compares a TS replay of random input streams against C#, run by both suites (M4).
- **Evidence status:** the WASM figures are public-report estimates, not measured on this machine. If `mmo-main` wants
  measured numbers, a ½-day spike (trimmed `browser-wasm` app running `Motor.Step` on one synthetic chunk: bundle bytes,
  cold start, µs per step via `[JSExport]`) can run before M1. My recommendation does not depend on it unless the
  runtime came in under ~300 KB, which no .NET wasm configuration does today.

## 8. Project layout

```
demo/MMORPG/MOTOR/
  Motor.slnx
  Mmorpg.Motor/            core (World, Terrain, Colliders, Step, Query, DetMath)
  Mmorpg.Motor.Sources/    adapters over TERRA / ASSET / DUNGN readers
  Mmorpg.Motor.Tests/      NUnit T1 (+ T2 soak fixture, [Category("Slow")])
  Mmorpg.Motor.Cli/        golden --write, soak, perf series
  ts/                      @mmorpg/motor (src/, sources/, test/ vitest), lab page (M4)
  golden/                  vectors (.json + .bin), fixtures
```

## 9. Open points

1. ✅ `Mmorpg.Motor.Sources` dependency exception granted (adapter only; core stays dependency-free).
2. Yaw → vector is a shipped `+ − × /` polynomial (twinned DetMath), never runtime sin/cos; pinned by the 65 536-yaw golden (D4).
3. SHARD tick rate: golden vectors are pinned at 1/30 s. If the tick changes, they are regenerated (they are parameter
   data, not a design change).
4. ✅ Characters face local +Z, left = +X (verified read-only: clip `displacement` Dodge_Forward (0, +0.33), Dodge_Left (+0.69, 0); AVATR mover yaw 0 = +z). Model yaw = facing yaw + π.
5. ✅ ASSET walk contract confirmed, no change needed. Tested with a 0.45 m step-up and 0.35 m radius on real catalogue-69 stairs
   (a 45° ramp through the nosings, with step bodies under it) and doorway sills (0.375 m).

## 10. M4 results (2026-11-07, closed with mmo-main's three items)

**Tools.** `Mmorpg.Motor.Cli`:
- `soak-terra`, `dungeons`, `perf`;
- `baseline` (the walker's stuck rate on flat ground);
- `export-dungeon`.

`ts/scripts/lab-smoke.mjs` loads every lab world in a private headless Chrome.

Adapters:
- `TerraSource.LoadBundle`: a whole TERRA bundle, props as colliders.
- `DungnSource.Colliders`: manifest + `tiles.bin`, with slot anchors and tile anchor offsets as in DUNGN's
  `ColliderRaster`, and an optional source label per collider.

**Engine changes found by the soaks** (C# and TS together; goldens regenerated after each, byte-identical):
1. **Re-clamp to the terrain after the end-of-step depenetration.** Feet ended up to 183 mm underground.
2. **Supports come from the body disc**, not the foot centre. Bodies fell into gaps narrower than themselves.
3. **Wedged safety net.** If the body is still inside after 4 passes, the horizontal move is undone (`StepFlags.Wedged`)
   and the feet are re-clamped.
4. **Broadphase cells are 4 m** (16 m overflowed in dense dungeons).
5. **Headroom.** `Contact.HeadTolerance` = 0.1 m:
   - overhead solids count only below `feet + height − 0.1` in the slide, depenetration and ceiling;
   - supports with a solid underside inside that band are rejected (the headroom guard).
   - DUNGN leaves 1.85 m under the upper slab around stairs and pits. Before this change, a body there was shoved up to
     1.5 m sideways or jumped its head into the slab.

**Terrain soak:** 16 km, 2 048 wanderers × 1 h, 221 M steps, 8 s wall.
- 0 steps under the terrain.
- 2 steps inside a solid, at 1.04 and 1.06 mm: wedged pockets.
- 0 falls.
- Stuck: 0.57 % of 10 s windows.
  - 0.33 % without contacts. That matches the walker's own baseline on flat ground: 0.27 % without homing, 0.49 % with
    it.
  - 0.24 % pressing steep slopes and props.
- **Caveat:** props are TERRA placeholders (footprint × height boxes), because the CLI bake has no catalogue.

**Dungeon soak:** 100 dungeons × 20 wanderers × 10 min (36 M steps), spawned on body-free reached spots.
- 0 under ground and 0 inside a solid, with homing on or off.
- 6–10 falls, all the same cause: **jumps chain onto props and then onto 4 m wall tops, and dungeon ceilings have no
  colliders**, so the body walks off the top of the dungeon. DUNGN/ASSET-side.
- Stuck: 4.9 % with the wanderers' straight-line homing, 3.2 % without.
  - Homing through mazes accounts for about 1.7 %.
  - Of the 3.2 %: 2.4 % is pressing walls (expected for random wanderers in rooms) and 0.8 % is without contacts. That
    is 0.3–0.5 % above the flat baseline: props and low steps.

**DUNGN cross-check** (100 dungeons, all doors open, controller-driven BFS):
- DUNGN walkable 1 073 305; MOTOR reaches **1 043 625 (97.2 %)**.
- Walkable but unreached:
  - **28 573** have their centre within body radius of a solid. Expected: DUNGN tests the cell, MOTOR the body centre.
  - **14 301** others, root-caused:
    - **14 120 closed islands** (no way in, no way out). On a flood over walkable cells minus clearance cells, only 55
      of them are reachable. So 99.6 % are cut off by **passages narrower than the body** that DUNGN's 0.5 m raster
      calls open.
    - What fills those gaps: structure walls `wall_half` 4 731 and `wall_tsplit` 2 747; dressing (chair + wall_corner
      2 137, box_large + chair 658, bed + table 439, stool, bench, tables); `torch_mounted` boxes at 1.62–2.77 m, head
      height, 1 210 + 152 + 140. **DUNGN-side** (passage width rule; dressing and torch placement), with torch collider
      depth as a possible ASSET item.
    - **44 one-way**: the exit from a `stairs_narrow` top is a 0.60 m step, more than the 0.45 m step-up and ASSET's
      0.2 m joint contract. **ASSET-side.**
    - **137** in islands under 4 cells.
    - **55 MOTOR-side suspects** (the grid reaches them, the controller doesn't). Not root-caused; recorded for M5.
- Reached but DUNGN-blocked: **13 194**. These are low dressing tops (≤ 0.45 m) that the body steps onto, and 994 spots
  standing on props more than 0.6 m above DUNGN's floor. A design difference, to settle with PATHS (it should use
  MOTOR's probe).
- Harness fixes on the way:
  - arrival anywhere in a cell counts (centres in openings narrower than about 1.2 m all lie within body radius of a
    jamb);
  - walkable cells win when keying a level (a stair ramp lies under the upper level's hole cells);
  - falling bodies settle for up to 30 steps (a 0.38 m gate sill at a stair top makes a brief hop onto the 45° ramp).
  - A snap-down of 0.65 m removed that hop, but it regressed the soak (6 726 inside steps), so it stays at 0.45 m.

**Perf (one quick run, single thread, 512 movers):**
- terrain 333 ns/step p50;
- dungeon 1 676 ns/step;
- 0 B allocated.

Client (lab HUD): 0.012–0.028 ms per frame for the hero at 30 Hz.

**Lab (R8):** `npm run lab` → `:5320/?world=kit|terra-hills|lake|synthetic|dungeon`.
- `lab-smoke.mjs` uses a private headless Chrome with its own temporary user-data dir.
- All 5 worlds load with 0 console errors, and the hero moves 5–10 m in 2 s on W.
- Screenshots: `img/lab-*.png`.

## 11. M5 report (2026-11-07)

**Verdict: YES.** MOTOR is ready for PATHS, SHARD, BOTRS and CLINT to build on.
- It is a deterministic C#/TS twin: bit-identical over 15 golden vectors × 10 000 steps. The vectors now hash the step
  flags too, and replay from snapshots is exact.
- Its collision passes 257 M soak steps with 0 steps under the ground, and inside a solid only in 5 wedged-pocket steps
  of at most 1.06 mm.
- It reaches 98.9 % of DUNGN-walkable cells on catalogue 73.
- It costs 333 ns/step on terrain and 1.7 µs/step in a dungeon, with zero allocation.

**Review (one high-effort pass, independent reviewer).** It found no C#/TS divergence. Fixed:
1. An unloaded chunk under the feet made the mover fall. It now holds the mover (`Blocked`).
2. The `Wedged` revert restored x and z but not y. It now restores y, vy and grounded.
3. Chunk revisions vs parallel stepping: the threading contract is now documented on `MotorWorld`. Mutation must not
   overlap steps, so the host applies revisions between ticks.
4. `Validate()` now covers the swim, wade and mount params and the body size.
5. `WetBits` length is checked at load (C# and TS).
6. `[module: SkipLocalsInit]`: the 4 KB candidate buffer is no longer zeroed every step.

Test gaps closed:
- the golden record now carries the u16 step flags, so C# = TS on flags is enforced;
- `M5Tests` cover an unloaded chunk under the feet and ahead, `RemoveColliders`, a ceiling (jump under the arch: the
  feet stop at 2.7435 − 1.8), a door closing on a body, NaN/∞/zero facing, a zero-length ramp, swim (no jump, exit
  onto the shore) and `Validate`;
- README drift fixed (§3.1 duplicates, §3.3 passes and broadphase size, §3.4 step-up, §4 stale sketch marked).

**Final numbers** (C# 43 tests, 0.5 s; TS 28 tests, ~1 s):

| | Result |
|---|---|
| Terrain soak, 16 km, 2 048 × 1 h, 221 M steps | 0 under the terrain; 5 steps inside a solid at ≤ 1.06 mm (wedged pockets between placeholder props); 0 falls; stuck 0.59 % (walker baseline 0.27–0.49 %) |
| Dungeon soak, catalogue 73, 100 × 20 × 10 min, 36 M steps | 0 under ground, 0 inside a solid, 0 falls (ASSET 73: ceiling colliders stop the wall-top walks); stuck 3.9 %, mostly pressing walls in rooms |
| DUNGN cross-check, catalogue 73 | MOTOR reaches 1 081 691 cells against 1 066 039 DUNGN-walkable. Walkable but unreached: 484 by clearance, 684 in closed islands, 48 one-way (gated sill at stair tops), 9 tiny. Reached but DUNGN-blocked: 16 877 low tops. Listed per cell in `MOTOR/reports/crosscheck-cat73.csv` for DUNGN |
| Perf, single thread, 512 movers | 333 ns/step on terrain, 1 676 ns/step in a dungeon, 0 B per step; lab HUD 0.01–0.03 ms per frame |

**Open, owned elsewhere:**
- DUNGN:
  - walkability = some free body-centre position inside the cell (erode by 0.35 m), which settles passage width;
  - gated sill at stair ends (landing rule);
  - dressing placement.
- PATHS: walk on MOTOR's probe, not `walk.bin` (low tops and clearance differ by design).
- MOTOR next, when PATHS asks: `MotorQuery` (sweep / overlap / walkability probe).

**Door ids (closed after M5, at mmo-main's request).** `DungnSource.Colliders` maps every `door` collider to its DUNGN
door record: door id = record index + 1, matched by the record's openable boxes on the same level. The step's
`doorsOpen` bit `id` opens exactly that door.
- Over 100 dungeons: 0 door colliders unmatched.
- `DoorIdTests` (fixture `golden/fixtures/dungeon-doors.json`, seed 5002): with only door A open the body walks through
  A but not B, and the reverse.
- The CLI cross-check and soak open every id.

## 12. Slice 1 (2026-11-07)

| Item | Status |
|---|---|
| S1.1 Canonical collider order + load-order golden | ✅ |
| S1.2 TS AssetSource twin (`@mmorpg/motor/sources`: `toLocal`, `chunkColliders`) | ✅ toLocal = C# on the 6 kit descriptors; C# `TerraSource.ChunkColliders` extracted as its twin |
| S1.3 `Mmorpg.Motor.Ecs` (Mover, InputRing, MotorStepSystem; input policy from SHARD/README + rule 5) | ✅ see below |

**S1.3 `Mmorpg.Motor.Ecs`** (refs Motor, NETWK contracts, Typhon.Engine/Protocol/Schema):
- `Mover`: the Typhon component, MoverState's layout, exact F32 owner codec (moved from SHARD); `ToState` / `From`.
- `InputQueues`: SHARD README §3.2 rules 1–5 (moved from SHARD's interim, unchanged behaviour); TS twin `InputQueue`
  (`ts/src/inputqueue.ts`). `golden/input-rule.json` (40 ticks: late start, gap, burst, overflow, reset) is written by C#
  and replayed tick by tick by TS; the C# test also asserts each rule directly.
- `MotorStep`: `Motor.Step` on a `Mover` from a `MoveCmd`, with the per-realm `doorsOpen`; equal to `Motor.Step` bit for
  bit (300-step test).
- Deviation from the M0 sketch: the parallel system body stays SHARD's `MoveSystem` (it already owns sessions, slots and
  replication). It composes `InputQueues` + `MotorStep`, so the step and the rule are MOTOR's, the plumbing SHARD's.

**S1.1 canonical order.** Client and server load colliders in different orders and groups. A cell's candidates are now
sorted by collider **content** (`MotorWorld.CompareColliders` / `compareColliders`: shape, role, doorId, then every geometry field
in a fixed order), never by id or insertion order. No placement key is needed: colliders with equal content are
interchangeable, so ties need no tie-break. Fields are normalised −0 → +0 at add.
- Why it matters: `Depenetrate` applies pushes sequentially (Gauss-Seidel) and `Slide` keeps the first of equal-`t` hits, so
  both depend on candidate order when the body touches several solids at once.
- Streaming: removed slot ranges are reused (first fit), and `RemoveColliders` only rescans the blocks under the group.
- Tests:
  - `OrderTests` / `order.test.ts`: the same world (kit plus a 40-collider overlapping pile) built in fwd, rev, stride and
    remove + re-add order gathers the identical content sequence at 1 089 probes. With the sort disabled, rev and stride
    fail in both twins (mutant checked).
  - Goldens `order-{fwd,rev,stride,readd}`: 10 000 steps through the pile from a spawn inside it. The four orders give one
    sha256 (`3d7829e8…`), byte-identical in C# and TS.
  - The 15 earlier goldens are unchanged by the sort.

**S1.4 `MotorQuery.SupportAt` / `supportAt`**, the first MotorQuery call: ✅. No current consumer (CLINT/SHARD switched to sending a real y off plain terrain); kept for PATHS (first user) and bots, per mmo-main.
- Rule: the highest of the terrain under (x, z) (solid, any height) and the collider surfaces with top ≤ yHint + StepUp,
  through the step's own `Contact.Support` (disc, ramp line, headroom guard); y rounded to float32 once; `None` (hole,
  unloaded, outside) leaves y unchanged.
- yHint = the previous y: climbs ≤ StepUp per call, descends without limit (a ledge or a stair top lands below), and a
  deck above the window is ignored (under a bridge stays under). Callers evaluate per server tick with the hint chained,
  seeded by a real y on enter or after a gap (CLINT/SHARD contract (a)–(c)).
- `golden/support.json`: 8 chained paths (stair ramp 0 → 4 m and a 4 m drop off its top, box ledge, table, doorway,
  terra-hills, across the world edge), [kind, float32 bits] per point, C# = TS. `LedgeStepDown_LandsBelow` pins
  mmo-main's ledge case. 150 ns/call, 0 B (kit).

**S1.5 snap-down onto terrain after a collider** (mmo-shard network sweep, 2026-11-07): ✅ walking off a collider top onto
terrain within SnapDown fell for 1–2 steps (149 of 737 ground→air transitions in a 570 k-step dev-8k probe, 500 wanderers,
catalogue-78 colliders). Step 7 now snaps to the terrain facet, as it does onto a lower collider. Both twins; all goldens
regenerated (C# = TS). Probe after: Air 2.29 %, every transition a real drop > 0.45 m off a collider. SHARD's 12.6 % counted
spawned, not-yet-stepped bodies (rule 5) as airborne.

**S1.6 `MotorQuery.Overlap` / `overlap`** (SHARD AC3, 2026-11-08): ✅ deepest overlap (m) into a blocking solid in the body band
at a feet position; 0 = clear. Assert ≤ 1 mm (Skin, then one float32 rounding), skip `Wedged` steps. `StepFlags.Depenetrated`
(~1 % of SHARD soak steps) is a sub-skin re-entry during wall slides, not "inside a solid". Golden: 867 kit probes in
`golden/support.json`, C# = TS; `Overlap_StepsLeaveBodiesClear` (3 000 steps in the pile: 0.0000 mm).

**S1.7 input rule 3 removed** (2026-11-08, proposed by mmo-shard/mmo-clint): ✅ exactly one step per tick once started; a burst
waits in the queue (cap 8). The 2-step catch-up made the true position jump 0.4 m in a tick, which observers saw as 12 m/s
segments. `golden/input-rule.json` regenerated; C# and TS assert ≤ 1 step every tick.
