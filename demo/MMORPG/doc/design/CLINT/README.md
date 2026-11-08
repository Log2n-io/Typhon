# CLINT — game client (slice 1)

**Owner:** `mmo-clint` — session link pending · **Status:** M0 design, for `mmo-main`'s approval · **Date:** 2026-11-07
**Brief:** [0MAIN/slice1-brief.md](../0MAIN/slice1-brief.md) · decisions D4, D6, D8, D12, D16, D17, D21, D25 · rules R1–R10

CLINT is a composition, not an engine: it wires TERRA's streamer and renderer, AVATR's character layer on RENDR, MOTOR's
TS step and NETWK's TS client into one browser app. It holds no rendering technique, no movement rule and no wire format
of its own. What it does own is the **game loop**: input, prediction, reconciliation, interpolation, camera and HUD.

Slice 1 AC this module answers: brief §3.1 (walk together, no visible input lag), §3.2 (corrections ≤ 1 cm p99 on a clean
LAN, snaps only under injected loss/latency), §3.5 (rules), §3.6 (one command for the dev server).

## 1. Constraints taken as given

| Source | Constraint |
|---|---|
| D12, D16 | `scene.useRightHandedSystem = true` before anything loads; +Y up, East +X, North −Z; camera yaw 0 faces North |
| D6 | `Engine(..., { useLargeWorldRendering: true, alpha: false, stencil: false })`; world positions double on the CPU |
| D4, D8, R4 | The MOTOR TS twin is the only movement code. CLINT calls `step()` at the server's fixed `dt`, with float32 state |
| MOTOR §2 | Facing is a unit vector `(fx, fz)`; character model yaw = facing yaw + π |
| R3 | CLINT never generates terrain: it reads baked chunks |
| D21 | Remote players are instanced (AVATR tiers); only the hero is a separate draw |
| R5, R9 | No mutable statics; every loop component takes `now` / `tick` as a parameter |
| mmo-main | Features first: HUD numbers only, no perf series; one perf checkpoint at the end through a D22 window |

## 2. App composition

```
main.ts            boot: engine, scene, URL params, login stub → session
├─ net/            NETWK TS client wrapper: connect, clock sync, input send, snapshot receive (mmo-shard's package)
├─ sim/            PURE (no Babylon): fixed-step clock, input ring, predictor, reconciler, interpolation buffers
├─ world/          TERRA world view (render) + MotorRing (collision chunks + colliders for prediction)
├─ actors/         hero (AVATR hero path) + remote crowd (AVATR instanced tiers), entity table keyed by entity id
├─ camera/         third-person orbit camera, terrain collision
├─ input/          keyboard/mouse → MoveInput intent (pointer lock on right button)
└─ hud/            debug HUD (DOM overlay, numbers only)
```

- **`sim/` is pure TS with no Babylon import.** It holds the game-loop logic that can be wrong, and it is tested
  with vitest against a fake network and a real `MotorWorld` built from MOTOR's fixtures (T1, < 2 s).
- One `ClientApp` instance owns everything (R5). There is no global state, and two instances in one page (a test
  harness, a split-screen debug view) work.
- **Frame vs tick:** Babylon's render loop calls `app.frame(nowMs)`. That drains the fixed-step clock (0..N ticks of
  `dt = 1/30 s`, capped at 5 per frame), then updates interpolation, actors, camera and HUD, then renders. Ticks are
  driven by the server's estimated clock (§5.1), not by frame count.

## 3. World streaming

There are two independent consumers of the same baked chunk bytes. **I keep them separate on purpose:**

| | Render (TERRA `ChunkStreamer`) | Prediction (`MotorRing`, CLINT) |
|---|---|---|
| Centre | camera | hero position |
| Extent | view distance, LOD rings, hysteresis | 3 × 3 chunks (768 m) around the hero's chunk, loaded at 5 × 5 |
| Data kept | LOD tiles; full LOD 0 only within LOD 2 | full `ChunkData` (heights, diagonal, holes, water, wet) + placed colliders |
| Correctness need | visual | **bit-identical to the server's `MotorWorld`** |

- Coupling prediction to the render streamer would tie a correctness property to render hysteresis, camera position
  and per-frame upload caps. A camera zoomed far out or a chunk dropped to LOD 3 must never change what `step()` sees.
- **The cost of keeping them separate is small.** `MotorRing` fetches the same chunk URLs, so the second fetch is an
  HTTP cache hit. It decodes with TERRA's `decodeChunk` in a worker, via MOTOR's `@mmorpg/motor/sources` `addChunk`.
  That is 9–25 chunks resident, and one row of 5 decoded per chunk crossing.
- **Colliders:** each chunk's prop and building placements become `PlacedCollider`s through MOTOR's sources (the TS twin
  of `AssetSource` + placements). Each is one collider group per chunk, removed when the chunk leaves the ring.
- **No chunk, no prediction:** if the hero's 3 × 3 is not fully resident, the predictor pauses. Inputs are still sent and
  the hero is drawn from server snapshots, like a remote player. HUD counter: `predict paused (ticks)`.
- Bundle source: a static baked bundle (`world.json` + `chunks/<cx>_<cz>.bin`, TERRA `bake-all` output) served by the
  dev server under `/world/`. The same URL scheme applies later on CloudFront (§7.1 of the module map). The TERRA dev
  host's `/api/generate` is not used by the game.

### 3.1 Local asset store (D26)

Every network read (world manifest, chunks, catalogue, descriptors, GLB, KTX2, decoders) goes through one `AssetStore`
(`CLINT/src/store/`): local store first, then the network. The HTTP cache is never relied on. Packages receive only a plain
`FetchBytes = (url) => Promise<ArrayBuffer>` (TERRA `WorldViewOptions.fetchBytes` + `loadManifest`; ASSET
`AssetCatalogue.load(base, { fetchBytes })`, which AVATR inherits through the pre-loaded catalogue). None of them depends on
CLINT.

**Backend: IndexedDB.** It is the only one of the three that stores the bytes and their metadata (size, last use, hash) in
**one transaction**, works in workers and in insecure contexts (LAN over http), and needs no second store for the LRU
index.

| | IndexedDB | Cache Storage | OPFS |
|---|---|---|---|
| Large binary values | yes (Chromium keeps big values as blob files outside the LevelDB log) | yes (Response bodies) | yes, fastest raw I/O (sync access handles, workers only) |
| Metadata for LRU / pin / GC | same database, same transaction, `used` index | none: needs IndexedDB beside it | none: needs IndexedDB beside it, no atomicity between file and index |
| Insecure context (LAN `http://192.168…`, slice 1 "LAN optional") | **works** | secure contexts only | secure contexts only |
| Corrupt or partial entry | detectable (length + hash in the same record) | partial writes possible, needs own check | partial file possible, needs own check |
| Complexity | one module | Request/Response shims + IDB | files + IDB + two-phase writes |

OPFS would win on raw read throughput for very large files. Our reads are 10 KB–1 MB chunks and GLBs, latency-bound
not throughput-bound (measured: 130 chunks served from IndexedDB in the same ~3 s streaming settle as from the network).
Revisit only if a measurement shows the store on the frame path.

**Rules (all implemented and tested, `test/store.test.ts`):**
- key = URL path + query (same origin) or full URL. Immutable names (D10 `<id>-<rev>`, TERRA `?b=<build>`) make the key a
  version. Unversioned pointers (`world.json`, `catalogue.json`) are **mutable**: network first, stored copy when offline;
- a record read back with a wrong length, hash or type is a **miss** (deleted, refetched, counted), never a throw;
- a store failure (quota, aborted transaction) never fails a read the network can serve (counted `storeErrors`);
- `put` clones synchronously, so a caller may transfer the returned buffer to a worker (TERRA does);
- concurrent reads of one key share one network read, and each caller gets its own buffer;
- budget: half the quota estimate (≤ 4 GiB, 1 GiB without an estimate). Over budget → LRU among **unpinned** entries
  down to 90 %. `pin(keys)` holds near-spawn chunks and core assets;
- `retain(keep)`: manifest GC at connect (the server announces bundle id + build and catalogue version; keys absent from
  them are dropped);
- `navigator.storage.persist()` is requested and its result shown in the HUD (null on insecure contexts).

**Landed in M1** (the real backend, not a pass-through: cheapest before loading code hardens). Pass-through remains only
as the fallback when IndexedDB cannot open. Measured with `scripts/smoke.mjs` on one persistent profile: first run 151
misses / 16.4 MiB from the network, after a browser restart 155 hits, 2 misses (the two mutable pointers), 0.4 MiB.
Open until mmo-asset's hook lands (format revision 62): GLB, KTX2 and decoder reads still bypass the store (Babylon fetches
them by URL).

## 4. Hero and remote players

### 4.1 Entity table

- `Map<entityId, Actor>`, filled by NETWK's interest enter/leave events. Per-actor state lives in typed arrays indexed
  by a pooled slot, never by draw index (AVATR §6.4 lesson). Actors are pooled, with no allocation per snapshot.
- The local player's entity id comes from the login reply. That entity is the hero. Every other entity is remote.

### 4.2 Hero

- An AVATR **instanced character pinned to the near tier** (CPU mixer every frame, receives shadows). This is the same code path as remotes, with region colours; mmo-avatr 2026-11-07, D21 allows the exception but does not require it.
- The position comes from the predictor's current state plus the visual error offset (§5.3). Between ticks the render
  position is **interpolated between the last two predicted states** (`alpha = accumulator / dt`). Without that, a
  30 Hz sim on a 60–144 Hz display judders.
- Locomotion input to AVATR comes from the predicted state: velocity `(vx, vz)`, facing, `mode` (ground / air / swim),
  and `StepFlags` Jumped / Landed.

### 4.3 Remote players and bots

- **Snapshot interpolation:** per entity, a ring of the last 8 snapshots `(serverTick, x, y, z, vx, vz, fx, fz, mode)`.
  The render time is `serverTickEstimate − interpDelay`, where `interpDelay = 2 ticks + jitter margin` (adaptive,
  clamped to 66–200 ms). Position is linear, and the heading ψ is lerped along the shortest arc, then turned into (fx, fz) with Math.sin/cos (rendering only, outside D4's twinned paths).
- When the buffer starves, extrapolate on the last velocity for at most 250 ms, then hold. HUD: `extrapolating` count.
- Remote `y` (mmo-shard 2026-11-07, network budget): **y == 0 means grounded on the terrain itself**. The client then
  takes the terrain height at the rendered (segment-evaluated) position: `MotorWorld.groundAt` inside the collider window,
  TERRA `groundAt` beyond (the terrain is single-valued, D7). Any other y (on a collider, airborne, swimming) is used as
  is. There is no other client clamp: the server is the truth (AC 3). Interest radius: players 160 m, bots 64 m. Motion
  tolerance 20–100 cm (near bound decided on a visual check in CLINT; the HUD shows segment corrections per tier).
- **Crowd tiers = AVATR option C** (Loïc 2026-11-07): near/mid on the CPU pose core, VAT from mid, additive hit slot,
  shadow LOD 40 m, tier-based shadow reception. Animation is driven from the replicated velocity, facing and mode
  (brief §2, AVATR row). CLINT passes the data; AVATR chooses the clip.
- Variety: each remote gets a character model + colours derived from its entity id (deterministic hash) until CHARS
  exists. The variety costs no draws (AVATR §6.4).

## 5. Prediction and reconciliation (D8)

### 5.1 Clock

- The server tick is authoritative. The client estimates `serverTick(now)` from NETWK pings (smoothed offset and RTT).
- The client simulates **ahead** of the server by `RTT/2 + inputLead` (`inputLead` = 1 tick + jitter), so each input
  reaches the server just before the tick that consumes it. The lead adapts from the server's per-ack report of how
  early inputs arrived (§6).

### 5.2 Loop (one client tick `t`)

1. Sample the intent (keys + camera yaw) → `MoveInput { forward, strafe, buttons, fx, fz }`, all values `Math.fround`ed.
   `fx, fz` come from the camera yaw via `Math.sin/cos`. That is legal under D4: the input is data both sides receive
   as float32, so no twinned code path computes it.
2. Store `(seq = t, input)` in the input ring (128 entries, about 4 s at 30 Hz).
3. `step(motorWorld, params, state, input, result)` → store the post-step `MoverState` (10 fields) under `seq`.
4. Send one `MoveCmd` (SDK seq). There is no redundancy: the transport is WebSocket/TCP, so loss shows up as late arrival, which the server's starve and catch-up rules cover (agreed with mmo-shard).

### 5.3 Reconciliation (on each server state for the hero)

The server sends `ackSeq` (the last input it applied) and the authoritative `MoverState` after it.

1. Compare it with the stored predicted state for `ackSeq`, **all 10 fields bitwise**.
2. **Equal** (the expected case: same MOTOR bytes, same world) → drop the ring entries ≤ `ackSeq`. HUD `match` +1.
3. **Different** → set `state = server state`, then re-step every stored input `ackSeq+1 .. t`, rewriting the ring. The
   rendered position must not jump, so the difference `old predicted − new predicted` is added to a **visual error
   offset** that decays exponentially (τ ≈ 100 ms). Above 2 m it snaps: offset 0, HUD `snap` +1. The correction size
   (mm) goes to the HUD histogram: p99 and max over a window. That is AC 3.2's number.
4. Replay cost: MOTOR measured 333 ns/step on the C# terrain, and TS is a few × that. 30 inputs (1 s of RTT) cost
   ≪ 1 ms. The replay is bounded at 64 steps. Beyond that, adopt the server state without replay and snap.

### 5.4 What bit-identity needs (risks, owners)

| Need | Owner | Status |
|---|---|---|
| Same `MotorParams` (incl. `dt`) as the server | mmo-shard sends them in the login reply (or the NETWK schema pins them) | ✅ full params in the login JSON |
| Same terrain chunks | TERRA bundle: same `bundle_id` / `build` announced by the server | ✅ login JSON |
| Same colliders, from the same ASSET catalogue revision and the same placement → `PlacedCollider` code | MOTOR sources (TS twin) + the server announces the catalogue version | ✅ agreed (MOTOR TS sources twin + catalogue in login) |
| **`step()` independent of collider insertion order.** The client inserts groups in streaming order, and the server in its own order. **Verified in `world.ts`:** `gather` returns candidates in per-cell insertion order, and collider ids are assigned in insertion order, so the two sides hold different candidate orders. Whether contact resolution is order-sensitive in the last bit is MOTOR's to answer | mmo-motor | ✅ done (MOTOR S1.1: content-sorted candidates, order goldens) |
| Same doors-open bitset per tick | not in slice 1 (no doors on the continent) | — |
| The server applies exactly the inputs the client sent, in seq order, one per tick | mmo-shard | ✅ agreed (§6 server rules) |

Any mismatch shows up as corrections on a clean LAN. The HUD makes it visible at once (`match` vs `corrected` ratio).

## 6. Wire contract (agreed with mmo-shard 2026-11-07; NETWK owns the schema, R6; SHARD README §3–4)

Typhon Subscriptions carry it. The single source is C# `Mmorpg.Netwk.Contracts`, and the TS side is generated
(`@mmorpg/netwk`, `catalogHash` checked at connect).

| Item | Content |
|---|---|
| Login | `POST /auth/login {name}` → `{token, wsUrl, tickRate, MotorParams (full, server authority), motorParamsHash (decode self-check), bundle_id, build, catalogue}`. CLINT steps with the received params. A mismatch fails the connect loudly |
| `MoveCmd` | C→S, one per client tick, Queued, SDK `seq` + `clientTick`: forward, strafe i8, buttons u8, fx, fz f32. No redundancy (TCP) |
| SELF (hero) | emitted on every tick where `lastSeq` advanced (an ack-only block when nothing else changed): `lastSeq`, `serverTick`, owner fields `queueDepth` u8 (after the consume, drives the input lead), `repeats` u16 (rule-2 count), the exact `MoverState`. An absent owner field equals the last value sent |
| Remotes | per slot: the raw motion-segment ring (serverTick, x, y, z, vx, vy, vz; a new segment when the error would exceed 2 cm), `positionAt(slot, τ)` with CLINT's τ, a velocity accessor, heading ψ (engine Heading, 10 bits, sent past 2°; f = (−sin ψ, −cos ψ), MOTOR §2), mode + mounted on change, on enter: name, kind, appearanceSeed |
| Enter / Leave | SDK store change lists {entered, updated, left} |
| Clock | SDK ping (4 Hz): RTT, server tick estimate |

Server rules: one `MoveCmd` consumed per player per tick, in seq order. Starved → the last input repeats (counted; SELF
corrects). Backlog > 2 → 2 consumed that tick. Queue cap 8, oldest dropped.

Collider order: canonical in MOTOR (S1.1, done). A cell's candidates are sorted by collider content, so results do not depend on load order, grouping or ids (order goldens, one sha C# = TS). Groups and chunks may stream in any order, applied between ticks, never during a step.

Wrapper `NetClient`: `connect`, `sendMove → seq`, `onSelf`, `remotes`, `clock`, `stats`, `close`. No allocation per
message: the store decodes into SoA columns and callbacks get reused objects.

## 7. Third-person camera

- Orbit around a pivot at the hero's head (feet + 1.7 m, D15), smoothed on the render position (not the tick position).
- Yaw/pitch with the mouse (right button = pointer lock), wheel zoom 2–15 m. Pitch is clamped to [−80°, +30°].
  Right-handed: yaw 0 looks North, negative pitch looks down (D12 measured values).
- **Movement is camera-relative (WoW style):** while a move key is held, the input facing = the camera's horizontal
  forward, so the hero turns to the camera. Free-look (left button) orbits without turning the hero.
- **Collision (slice 1 = terrain only):** march the boom from the pivot to the desired camera position against
  `MotorWorld.groundAt` (the same triangles as the render, D7/D24), and pull in to the first point closer than 0.3 m
  above ground. A zoom-out after a pull-in is eased (no pop). Collider occlusion (buildings, dungeons: module map §9.3)
  comes later. It is listed in §9.
- Pure maths (boom, clamp, yaw → facing) lives in `camera/` without Babylon, tested with 3-4-5 data (D12).

## 8. Asks to other modules (sent with `mmo-main` in copy once this design is approved)

| To | Ask |
|---|---|
| `mmo-terra` (+ Loïc) | 1. Export a **world view** from `TERRA/web` as a package (`@mmorpg/terra`): the composition `main.ts` does today (streamer, patches, props, grass, roads, sky, sea, lanterns, terrain/water materials), constructed from `(scene, manifest, chunkBaseUrl, assetBaseUrl)`, with `update(camX, camY, camZ)` and `dispose()`. The editor panels stay in the editor. 2. Loading a **static baked bundle** (`world.json` + chunks under a base URL) besides the dev host's `/api`. 3. `decodeChunk` exported from the package (MOTOR's sources import it by relative path today) |
| `mmo-avatr` (AVATR paused, via `mmo-main`) | The character layer as a package: **hero** (create from model id + colours; `setLocomotion(vx, vz, fx, fz, mode, flags)`; `setTransform(x, y, z, yaw)`) and **crowd** (`add(id, model, colours)`, `remove(id)`, per frame `set(id, x, y, z, fx, fz, vx, vz, mode)`, then one `update(camera)` that does tiers, culling and uploads). Tier parameters exposed. No per-frame allocation |
| `mmo-motor` | 1. The TS sources twin of `AssetSource` + TERRA placements → `PlacedCollider` (the server uses the C# one). 2. **Confirm that `step()` is independent of collider insertion order**, or make `gather` order stable (sort by a key both sides share). 3. A golden replay vector with chunks/colliders added in two different orders (C# and TS) |
| `mmo-shard` | §6 messages and the one-input-per-tick rule. The server announces `MotorParams`, bundle id/build and catalogue version at login |

## 9. Debug HUD (numbers only)

One DOM overlay, refreshed at 4 Hz from counters the loop increments (no allocation per frame). `F3` toggles it.

| Group | Numbers |
|---|---|
| Frame | fps, page CPU per frame (`scene.render()` + loop, ms p50/p99 over 2 s), draw calls |
| Net | RTT, jitter, server tick, client lead (ticks), bytes/s in/out, snapshots/s |
| Prediction | unacked inputs, `match` / `corrected` / `snap` counts, correction size p99 / max (mm), predict-paused ticks, replay steps max |
| World | render chunks loaded / in flight, MotorRing chunks / collider groups, hero chunk (cx, cz), hero x y z |
| Actors | remotes total, per tier (near / mid / far / VAT), extrapolating |

Fault injection for AC 3.2, from URL params on the client side: `?lag=ms&jitter=ms&loss=%`, applied in `net/` to both
directions.

## 10. Packaging and runnability

- **Location:** `demo/MMORPG/CLINT/` (Vite app, package `@mmorpg/clint`, private). When `client/` lands (wave 0 §4.3),
  it moves to `client/apps/game` **if `mmo-main` decides so**. Until then, dependencies are `file:` deps exactly as RENDR is
  consumed today: `@mmorpg/rendr`, `@mmorpg/asset`, `@mmorpg/motor`, and the TERRA, AVATR and NETWK packages once §8
  delivers them. Babylon is pinned at 9.26.2 like every other package.
- **One command (AC 3.6):** `npm run dev` in `CLINT/`. The Vite dev server serves the app, proxies `/ws` to the shard,
  serves `/world/` from the baked bundle directory and `/asset-serve/` from asset serve (5300), as TERRA does.
  `?shard=host:port` overrides the default.
- **Offline mode** `?offline=1`: a local loopback "server" that runs the same MOTOR `step` on the received inputs. It
  exercises prediction, the HUD and the camera before SHARD exists. Its scope stays a dev harness, never a second
  server.
- **Tests (R7 T1):** `sim/` (predictor match on an identical world; reconciliation with injected loss/latency keeps
  corrections at 0 when the worlds agree and converges when they do not; replay bound; interpolation and extrapolation
  caps; clock lead adaptation) and `camera/` maths. Target < 2 s.
- `check-deps`: CLINT → NETWK (TS), RENDR, AVATR, MOTOR (TS), ASSET (TS reader), TERRA (TS world view). **TERRA is
  not in the §5 CLINT row:** `mmo-main` adds it to the table (the brief already lists TERRA's streamer as a CLINT input).

## 11. Milestones

| | Content | AC |
|---|---|---|
| M0 | This design | `mmo-main` approval; §8 asks sent |
| M1 ✅ | Shell + world: engine/scene per §1, TERRA world view from a static bundle, free camera, HUD frame/world/store groups, **D26 AssetStore on IndexedDB** | World renders from `/world/` (dev-8k-seed1: 130 chunks, 0 failures, 19 draws); 0 console errors; HUD numbers live; store survives a browser restart (155/157 hits); `test/store.test.ts` 9 tests / 0.5 s |
| M2 🔄 | Hero + offline prediction: MotorRing, input, predictor, third-person camera, AVATR hero, `?offline=1` loopback | Walk the world offline; `sim/` tests green; `match` = 100 % in offline mode |
| | *M2 status 2026-11-07:* | ✅ predictor/reconciler (bitwise, replay ≤ 64, smoother), MotorRing (5 × 5, hero-centred, through the store), orbit camera with terrain collision, input (WASD, Space, Z walk, RMB/LMB look, wheel), AVATR hero, offline loopback with SHARD rules 1–5 and in-order lag/late injection. Tests 25 / 0.6 s (0 corrections at any constant lag, corrections only after server repeats). Live: walk + jump at the town 1 spawn, 0 corrections clean, 0 at 100 ms lag live, no login correction after rule 5. ✅ colliders (MOTOR S1.2 `chunkColliders`, one group per chunk; live: the hero stops against a town building, 0 corrections). ⏳ GLB/KTX2 through the store (ASSET rev 62); first-run cost of the collider table: one descriptor per world.json asset (1 249 reads, cached after) |
| M3 ✅ | Network: NETWK client, login, clock, reconciliation, remotes with interpolation + AVATR crowd tiers | 2 browsers + bots on the shard: AC 3.1; corrections ≤ 1 cm p99 on LAN; snaps only with `?loss`/`?lag` (AC 3.2) |
| | *M3 status 2026-11-08:* | ✅ (8fa2decd: 50 bots, hero 0 corrections, 0 console errors) **real shard**: RealNetClient over @mmorpg/netwk (login through /auth, socket through /ws on the page origin, catalogue pinned to the login, connect refused on any mismatch; seq offset fixed at the first send; reconcile on SELF AckSeq = last input stepped, u16 unwrapped; input-lead control keeps the server queue at 1, starting one tick ahead). Live on a private shard + 50 BOTRS bots: hero 0 corrections in 4 of 5 runs after the AckSeq fix; the 5th had 1, after 8 server repeats caused by frame hitches while 50 bot models loaded (seq mismatch 0, refused 0), 50 remotes, 0 missing samples. Remote correction readout: segments are continuous (0 jump by construction), so the #1615 check is visual. FakeNetClient (`?net=fake`) stays for offline dev and tests. Tests 30 / 0.6 s. ✅ reconnect (mmo-shard resume/retire semantics): link drops are resumed by the SDK (`reconnect: 'resume'`, same body, no ghost) → `onSession` → rebind (history reset, seq restarts, remotes rebuilt); `onClosed` 4101 (unknown token: grace expired or shard restarted) → fresh login, new body at the town spawn, backoff 0.5 s → 10 s. sendMove never throws (SEND_NOT_CONNECTED), and the render loop survives a throwing frame. Live: shard killed at 25 s, restarted → 4101 at 35 s → new session by 37 s, 0 corrections before and after. Same-body resume, live in a browser through mmo-shard's cut-relay (two RST cuts 30 s apart): 2 × onSession('resumed'), 0 new sessions, 0 corrections, server ticks continuous. Test `reconnect.test.ts`. Tests 31 / 0.6 s. ⏳ the AVATR WebGL errors seen once during model loads |
| M4 🔄 | Report + the single review, then the perf checkpoint in a D22 window (through `mmo-main`) | Review findings fixed; numbers reported |
| | *M4 status 2026-11-09:* | 🔄 review done (2 agents) and every finding fixed: u16 seq wrap (AckMapper, test across 65 535→0), send-then-predict (refused / disconnected ticks neither predicted nor numbered: no lone walking, no off-by-one), bad or foreign chunk bytes caught + store invalidate + backoff, collider-table mismatch caught, reconnect wedge (Reconnector, tested), IndexedDB open timeout/blocked/versionchange, eviction re-check + no futile rescans, retain/invalidate never throw, pins (spawn chunks, world.json) and manifest GC wired, heading sampled at the render tick (history ring), remotes in typed columns (no per-frame Map churn), preallocated correction diagnostics, bounded apply per tick, listeners released, ClientApp.dispose, camera near floor, clocks injected. Tests 54 / 0.41 s (store.whenIdle instead of sleeps; the pure `@mmorpg/terra/bundle` import keeps Babylon out of T1). SEND_SESSION_PENDING (−3) covers the WELCOME→first-SELF window. Live (50 bots, walk + jump + RST cut, contract dc713663): resumed, 0 corrections, 0 seq mismatches, 0 console errors, gap ticks paused. ⏳ perf checkpoint (≤ 10 min D22 window via mmo-main) |
| | *M4 parked 2026-11-08 (Loïc, token budget):* | ⏸️ perf: window #15 (500 bots) gave 60 fps (2.3 ms CPU p50, 0.15 % missed vsync) and no heap growth, but major GCs up to 20.6 ms at 232 kB/frame. Since then (same-condition, 100 bots): CLINT cuts + TERRA cuts → 87.6 kB/frame; AVATR asked (~8.5 %), not answered. GPU timer + state probe wired (perfGpu=1 / perfState=1), unique login name per load. Remaining: one short final window for pass/fail (major GC ≤ a frame). Remote motion: SDK render clock + newest-segment evaluation + glide; straight line ≤ 7 mm/frame in steady walking; post-acceleration corrections need an engine emit-on-velocity-change (asked of mmo-shard / mmo-typhon) |

## 12. Open points

1. **`client/` workspace vs `CLINT/`:** `mmo-main`'s instruction says write in `demo/MMORPG/CLINT/`, and the brief's wave 0
   says `client/apps/game`. I start in `CLINT/` and move only on `mmo-main`'s word.
2. Tick rate: MOTOR's golden vectors are pinned at 1/30 s. CLINT takes `dt` from the server and assumes nothing.
3. Camera collision with colliders (buildings, dungeon ceilings) is deferred to the dungeon slice (module map §9.3).
4. Hero model choice (login stub): a fixed model + colour picker in the URL until CHARS exists.
