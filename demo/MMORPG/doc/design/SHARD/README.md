# SHARD + NETWK + GATES skeleton + BOTRS (minimal): slice 1 design

**Owner:** `mmo-shard` — session link pending · **Status:** Designed (draft for `mmo-main`'s approval) · **Date:** 2026-11-07
**Brief:** [0MAIN/slice1-brief.md](../0MAIN/slice1-brief.md) · decisions D2, D4, D7, D8, D11, D16, D22 · rules R1–R10

One document for the four modules while slice 1 is small; each gets its own README when it grows (R10).

## 0. The one idea

**Typhon Subscriptions already is the replication layer.** Interest (sphere + hysteresis around the controlled entity),
motion segments, quantized catalog-driven wire, typed commands with `seq`, `SELF` with `lastSeq`, owner fields, sessions,
resume, the .NET client and the TS SDK with codegen are built and proven by SWG
(`claude/design/Subscriptions/`, `TatooineReplication.cs:2424`). So NETWK is **declarations + generation**, not a protocol,
and SHARD is **composition**, not a network stack. Anything this slice finds missing in the engine is fixed in the engine
(the SWG rule), never worked around in the demo.

## 1. Tick loop (SHARD)

- **30 Hz**, one `TyphonRuntime` (DagScheduler), dt = 1/30 s = MOTOR's golden step (D8). Clock: SHARD implements KERNL
  `ISimClock` from the runtime tick (R9); nothing reads wall time.
- **Systems, in order:**

| Phase | System | Owner | Body |
|---|---|---|---|
| Engine-Pre | session events, command drain | engine | built in |
| Input | `SessionSystem` | SHARD | `Opened` → spawn a `Player` at the town spawn, `Control(entity)`; `Closed{resumable}` → keep body until `ResumeExpired`; else destroy |
| Input | `InputSystem` | SHARD | per session: queued `MoveCmd`s → the entity's input ring (§3.2) |
| Sim | `MotorStepSystem` (parallel over players) | `Mmorpg.Motor.Ecs` (mmo-motor, with me) | per entity: pop k inputs (§3.2), `Motor.Step` k times, write `Mover`, `WriteSpatial`, `Replicate` |
| Fence / replication | engine track | engine | push, gather, frames |

- **Zero allocation per tick** in steady state (AC4): inputs in fixed rings inside a component, no LINQ, no closures,
  `[LoggerMessage]` only.
- **World load:** at start, SHARD loads the TERRA bundle into one read-only `MotorWorld` through `Mmorpg.Motor.Sources`
  (MOTOR's soak does 16 km in one process). Chunk revisions (DYNTR, later) are applied between ticks (MOTOR M5 threading
  contract). Collider groups load in any order (MOTOR orders them by content). Doors: `doorsOpen` is a per-realm bitset SHARD supplies to `MotorStepSystem`; on the continent in slice 1
  it is empty.
- **Writes only in tick.** Ops/test mutations go through a staged in-tick write (SWG's `WriteInTick` lesson, EW-02).

## 2. Entities and components

One archetype for humans and bots: bots are players through the real protocol (brief §1).

```csharp
[Archetype, Replicated] Player
  Comp<Mover>       // MOTOR MoverState: X Y Z Vx Vy Vz Fx Fz (f32), Mode, Flags  — [SpatialIndex] on position
  Comp<InputRing>   // fixed 8 × MoveInput + head/count + lastSeq (u32), lastClientTick
  Comp<PlayerInfo>  // Name String64, SessionId u32, Kind (Human | Bot)
```

- `Mover` **is** MOTOR's `MoverState` layout (owned by `Mmorpg.Motor.Ecs`), so the step reads/writes it in place.
- Spatial grid: `ConfigureSpatialGrid` over the 16 km world (D16 origin at centre, ±8 192 m). `pos` at 24 bits = 0.98 mm
  (D3: 64 km later needs 26 bits; a parameter).

## 3. Replication model (NETWK declarations, SHARD profile)

### 3.1 What each client sees

| Section | Fields | Codec | Why |
|---|---|---|---|
| public | position | `Motion(Mover, Tolerance 0.02 m, Teleport 21 m/s)` | engine motion segments; remote players extrapolated by the SDK. 21 = 1.5 × mount 14 m/s |
| public `look` | yaw (server-only `atan2` of MOTOR's facing, outside the twinned path) | `Heading(8 bits = 1.4°, tolerance 2°)` | engine heading transform: sent only when it turns more than the tolerance. #1613 was filed in error and is closed |
| public `state` | Mode (Ground/Air/Swim), Mounted | enum bits 2 + bool | AVATR picks locomotion from mode + SDK velocity |
| public on-enter | Name | `Str(31)` | |
| **owner (SELF)** | the full `MoverState`; `queueDepth` u8 (after the consume); `repeats` u16 (cumulative rule-2 count) | **`Codec.Exact` f32 ×8 + mode + flags**; u8; u16 | reconciliation needs the exact float32 state, not the 1 mm quantized position (D4/D8); queueDepth drives CLINT's input lead |

- Remotes are **interpolated** by CLINT about 2 ticks behind: NETWK's TS wrapper exposes each entity's raw motion
  segment ring (serverTick, p xyz, v xyz) as well as `positionAt`. To check: whether the SDK's adaptive render delay
  (150–300 ms) can go down to ~2 ticks + jitter.
- The login reply carries the full `MotorParams` (the client steps with those), their hash, bundle id + build and the
  ASSET catalogue version; `NetClient` refuses the connect on a mismatch, as it does for `catalogHash`.
- SELF reaches the client on every tick where `lastSeq` advanced, ack-only when nothing else changed (engine, Subscriptions
  11 §2); absent owner fields equal their last sent value.
- MOTOR orders colliders by content (S1.1), so groups load in any order and no collider key is needed.

- Profile `player`: `Sphere(160, leave: 176).AroundControlled().Of<Player>()`. Radii are a parameter; AC1 is checked at
  the town spawn where the bots crowd. CLINT's crowd tiers run on top of this set client-side (option C).
- Profile `bot`: same sphere, smaller radius (64 m): a wanderer needs nothing far, and 500 bots × 160 m spheres in one
  town is the dominant replication cost for no consumer. Measured at the checkpoint, not tuned before.

### 3.2 Input → authority → reconciliation (the core of AC2)

- **One `MoveCmd` = one MOTOR step.** Client sends `MoveCmd{ forward, strafe, buttons, fx, fz }` every client tick (30 Hz),
  `Queued` (never `LatestPerSession`: coalescing drops inputs the client already predicted, which breaks exact replay).
- Server rule (agreed with mmo-clint and mmo-motor; owned by `Mmorpg.Motor.Ecs`, pinned by a MOTOR golden):
  1. exactly **one** input per tick per player, in seq order = one MOTOR step;
  2. queue empty → step with the last input again (counted); the next SELF corrects the client, which only happens under
     loss or jitter (AC2 allows it);
  3. ~~backlog > 2 → that tick consumes 2~~: **deleted 2026-11-08.** Two steps in one tick make the TRUE position jump (0.4 m at run
     speed), and observers then get segments at 12 m/s and 5.5 m/s for a body walking 6 m/s. A burst now waits in the queue, and the
     client's lead control (queueDepth → ~1) drains it. Clients pace inputs to the server's frames (CLINT, BOTRS);
  4. queue cap 8, oldest dropped (counted);
  5. a session that has never sent an input is not stepped at all; rule 2 starts with its first input. Otherwise the
     steps before the first input arrives would make every login start with a correction (mmo-clint measured 333 mm).
- `inputEarlyTicks` (owner i8): the ring depth at consume time, which drives CLINT's input lead.
- `SELF` carries the owner `MoverState` and **`AckSeq`**, the seq of the last input actually stepped, in the same group.
  Client: state ← SELF, replay inputs with seq > `AckSeq` through MOTOR TS, and compare with its prediction history to get
  the correction (AC2 metric: |Δpos| p99, logged by the client HUD and by the bots).
- **Not the engine's `lastSeq`:** it counts inputs drained into a tick, including ones the input rule still queues. Reconciling
  on it put the state one step behind at queue depth 1, a correction at every change of motion (mmo-clint, 2026-11-08). The
  shard mirrors MOTOR's queue FIFO (`SeqRing`) to know the stepped seq.
- Same bytes both sides (MOTOR golden vectors), so on a clean LAN the expected correction is **0**; non-zero = a twin bug
  or a dropped/repeated input, both counted.
- **Rule the client must mirror:** "no input ⇒ repeat last" happens only server-side when the budget allows; the
  client never predicts a step it did not send. Writing this down as a test vector shared with mmo-clint.
- Command rate: `Rate(perSecond: 40, burst: 60)` (default 20/s is below 30 Hz).

### 3.3 Interest management

Engine-side, nothing custom: sphere + leave hysteresis + per-cell enter budget + frame byte budget (Subscriptions 09, 15).
The only app choice is radius per profile (§3.1).

## 4. Wire contract (NETWK, R6)

- **Single source:** `NETWK/Mmorpg.Netwk.Contracts` (references `Typhon.Protocol` + KERNL only, `netstandard2.1`
  ready): `[ReplicatedMessage] MoveCmd`, `[Replicated]` attributes on the replicated components, `LoginRequest/Reply` DTOs
  for GATES.
- **C#:** the Typhon.Protocol source generator (built). Server, bots and tests share the assembly.
- **TS:** `typhon-codegen catalog.json -o client/packages/netwk/src/gen` (built, Phase 2.8): decoders, typed accessors,
  typed command builders, `catalogHash` checked at connect. A field rename is a compile error on both sides.
- **Catalog without a client (built):** `Mmorpg.Shard --dump-catalog <path>` builds and starts the runtime and writes
  `TyphonRuntime.SubscriptionsCatalogJson`; it serves nothing. It lives in SHARD, not NETWK, because the archetype
  declarations are SHARD's and the `.Ecs` adapters' (NETWK may not reference them). Output: `NETWK/catalog.json`, then
  `node src/Typhon.Client.TypeScript/bin/typhon-codegen.mjs NETWK/catalog.json -o NETWK/ts/src/gen`.
- **Gap found (M1):** `typhon-codegen` emits decoders and the catalog hash only. It does not emit the typed command
  builders and accessors that Subscriptions 05 §2 lists. Without them, a TS `MoveCmd` field typo is caught only at
  connect (catalog validation), not at compile time, which falls short of R6. Engine issue
  [#1614](https://github.com/Log2n-io/Typhon/issues/1614); connect-time `catalogHash` validation is the interim (mmo-main).
- **Transport:** WebSocket via `Typhon.Subscriptions.AspNetCore` (`/ws`) for browsers; bots use the built-in TCP
  listener (loopback, cheaper than WS framing, same protocol).
- **Agree with mmo-clint:** the TS package shape, the SELF/replay API, the shared "repeat last" vector.

## 5. GATES skeleton

- `POST /auth/login {name}` → `{token, wsUrl}`; token = opaque 128-bit, in-memory table, name uniqueness only.
  `subs.Sessions.Admit` maps token → `appData` (player record id). Rate limit per IP (token bucket in ticks, R9).
- Kinds: `player`, `bot`. Bots get tokens from a `--bot-tokens <n>` startup switch (SWG lesson: HTTP signup limits cannot
  feed a swarm).
- No accounts, no persistence beyond position (brief §1 "Out").

## 6. BOTRS (minimal)

- `Mmorpg.Botrs` exe: N wanderers over `Typhon.Client` + `Mmorpg.Netwk.Contracts`; **never** SHARD (check-deps).
- Each bot: picks a heading, holds it 2–8 s (seeded KERNL RNG per bot), sends `MoveCmd` at 30 Hz from one shared timer
  thread (SWG `BotSwarm` pattern: one timer, not N). Optional local MOTOR prediction off by default (bots do not need it);
  on with `--predict` it measures AC2 corrections at scale.
- **Connection discipline:** connect staggered (≤ 200/s), keep-alive, no reconnect by default, no churn. The TIME_WAIT
  wall (~1 300 conn/s on one Windows box) is never approached.
- Reports: connected / closed (events + codes), commands sent, corrections p50/p99 (with `--predict`).

## 7. Projects (R1)

```
SHARD/Mmorpg.Shard/         exe: ASP.NET Core host, runtime, systems, world load      → every *.Ecs, GATES, NETWK, Motor.Sources
SHARD/Mmorpg.Shard.Tests/   T2 (in-memory runtime, tiny world) + T3 (shard + 2 .NET clients)
GATES/Mmorpg.Gates/         token table, admission policy (pure, KERNL only) + Tests (T1)
NETWK/Mmorpg.Netwk.Contracts/, Mmorpg.Netwk.Cli/ (catalog dump), client/packages/netwk (generated TS + thin wrapper)
BOTRS/Mmorpg.Botrs/         exe                                                          → NETWK, MOTOR, KERNL
MOTOR/Mmorpg.Motor.Ecs/     mmo-motor (+ me): Mover component, MotorStepSystem, input-ring policy
```

**Deps-table ask (mmo-main):** `Mmorpg.Motor.Ecs` needs NETWK (`MoveCmd` → `MoveInput`); the table already allows
`*.Ecs → NETWK`. `Mmorpg.Shard → Mmorpg.Motor.Sources` (TERRA reader through MOTOR's adapter): please confirm it is
covered by "SHARD → TERRA bundle readers".

## 8. Tests (R7)

- T1: GATES token/limit policy; input-ring + step-budget policy (pure, in Motor.Ecs or a SHARD core lib).
- T2 (< 10 s): in-memory runtime, synthetic MOTOR fixture, 1 player: N inputs → server state == local `Motor.Step` replay,
  byte for byte; dropped/late/burst inputs follow the budget rule.
- T3: shard + 2 `Typhon.Client`s: each sees the other enter/move/leave; SELF `lastSeq` + exact state reconcile to 0 error.
- T4 soak (manual, AC3): 500 bots × 30 min, server asserts 0 under terrain / inside solid from MOTOR step flags.

## 9. Build order

1. NETWK contracts + catalog CLI + TS codegen wired; GATES stub.
2. `Mmorpg.Motor.Ecs` with mmo-motor; SHARD host ticking real movement (T2).
3. Replication profiles, SELF reconciliation path (T3); hand the TS package to mmo-clint.
4. BOTRS; soak (AC3); the single perf checkpoint (AC4: tick p50/p99 at 500 and 2 048 bots, alloc/tick, bytes/s/client),
   CPU-only so outside D22 windows except when CLINT measures alongside.

### 9.1 Status (2026-11-07)

| Step | State |
|---|---|
| 1 NETWK contracts, catalog dump, TS codegen, GATES stub | ✅ GATES 8 T1 tests |
| 2 SHARD ticking movement | ✅ against a **stub mover** (`--stub-mover`, `StraightLineMover`: flat, no collision). The shard refuses to build without the switch. `Mover`, `InputStats` and the input rule (`InputQueues`) live in SHARD temporarily and move to `Mmorpg.Motor.Ecs` |
| 3 replication profiles, SELF reconciliation | ✅ Player projection (public: motion, y, yaw `Heading`, mode, mounted; on enter: kind, seed, name; owner: exact `Mover` + queueDepth + repeats); `player`/`bot` profiles, `AroundControlled` spheres. T3: 2 real clients over TCP, SELF state byte-equal to a local replay, each sees the other (5/5 runs, ~1 s) |
| 4 BOTRS | ✅ minimal: `--bot-tokens <n> <file>` on the shard, bots over the built-in TCP listener, staggered connects, wander. Smoke: 100 bots × 15 s, 0 failures, 30 cmd/s each. Soak + perf checkpoint wait for MOTOR |

Swap when `Mmorpg.Motor.Ecs` lands: delete `IMover`/`StraightLineMover`/`InputQueues`/`Mover`/`InputStats` and the switch, register
`MotorStepSystem`, load `MotorWorld` through `Mmorpg.Motor.Sources`, and fill the login reply's MotorParams, bundle and catalogue.

### 9.2 Network (2026-11-07, Loïc's top priority)

- **Swap done:** MOTOR (`Mmorpg.Motor.Ecs`) replaced the stub. World `TERRA/generated/bundles/dev-8k-seed1`, colliders from ASSET
  `catalogue-78` through `AssetSource.CatalogueResolver`, the resolver CLINT uses too. The login reply carries the bundle, catalogue version and
  MotorParams, and a client refuses the connect on any mismatch.
- **Projection in a builder** (`ShardReplication`), with run options: `--tolerance`, `--heading-tol`, `--bands on|off`, `--bot-radius`.
- **y:** sent only off the terrain (airborne, swimming, on a collider), in its own `air` group. On the terrain it is 0, and the client takes the
  terrain height at its rendered position.
- **Sweep**: 500 bots spawned at the first town of dev-8k (POI 0), all inside each other's 160 m sphere (~485 held per client), 30 Hz,
  measured client-side, mean of 5 × 5 s windows:

| Tolerance | Bands | B/s per client | Segments/s per held entity | B/s per held entity |
|---|---|---|---|---|
| 0.2 m | on | 10.8 K | 1.24 | 22 |
| 0.5 m | off / on | 7.4 K / 7.1 K | 0.74 / 0.68 | 15 |
| 1.0 m | on | 5.7 K | 0.48 | 12 |

- State updates are ~0.2/s per entity, nearly all heading (5° deadband). y is never sent in town (0 % off terrain).
- What breaks segments (per body-second, MOTOR step flags): facing changes 0.22, wall contacts 0.11. Each costs ~2 segments with the 0.2 s
  acceleration ramp. Bots turn every 2–8 s; players' input decides the real rate.
- An earlier run spawned at world (0, 0) in rough terrain: 2.5× the segments, from steep-facet slides (0.71 per body-second) that wanderers walk
  into and players avoid. That run also exposed a MOTOR snap-down bug (fixed by mmo-motor) and a counting artifact (bodies not yet stepped).
- Engine follow-ups filed by mmo-typhon: #1615 per-band tolerance, #1616 ground-clamped motion mode.
- **Default (Loïc, 2026-11-08):** tolerance **0.5 m near**, with band tolerance ×2 / ×4 / ×8 beyond 30 / 60 / 120 m (#1615, a 160 m sphere).
  Baseline: **7.1 KB/s per client and 0.68 segments per entity per second** with ~485 held in the town crowd. That was measured at 0.5 m with
  rate-only bands; the band multipliers can only lower it, but the default as shipped has not been re-measured yet. 0.2 m with band tolerance cost
  9.1 KB/s and 0.92 in the same crowd, because most remotes sit within 60 m.

### 9.3 Reconnect (2026-11-08)

- A link that dies (RST, network drop) is resumable. A client presenting its resume token within `ResumeGraceMs` (60 s) gets the same body,
  pose intact. Without one, the body retires at the end of the grace and its login name is released.
- NETWK `NetClient` `reconnect: 'resume'` does this (first try ≥ 0.5 s); `onSession('resumed' | 'new')`; `onClosed(4101)` = log in again.
- T3 `ResumeTests` (resume = same body, bit-exact; no resume = retired + name freed) and the TS live test `live.resume.test.ts`.
- **Engine #1620** (P1): a resume HELLO that arrives before the shard has seen the link die opens a fresh session (the token is armed only at
  the resumable `Closed`), which leaves a ghost body for the grace. The tests wait for `Closed{Resumable}`; the fix is Loïc's call.
- **Engine PR #1618** (pending): a session-event test seam (`SessionEvent.Create`, `ISessionRequests`, `RecordingSessionRequests`). Once it
  merges, the session system's lifecycle gets T1 tests, and NETWK drops its `@ts-nocheck` post-processing.

### 9.4 Soak and checkpoint (2026-11-08)

Real world (dev-8k, catalogue-79), town spawn, tolerance 0.2 m with band tolerance, bot radius 64 m. Tick figures come from the engine's own STATS.

| | Result |
|---|---|
| AC3, 500 bots × 5 min, 4.37 M body-steps | **0 under the terrain**; 0 connect failures and closes. `Depenetrated` on ~1 % of steps (asked of mmo-motor: wall-slide push-out or a real overlap) |
| AC4, 500 bots | tick p50 1.2 ms, p99 20–45 ms; ~2.9 KB/s per client (~65 held) |
| AC4, 2 048 bots | tick p50 4.2 ms, p99 26–39 ms; ~4.6 KB/s per client (~210 held) |
| Allocation | ~130 KB/tick (500) and ~235 KB/tick (2 048), whole process: **fails "≈ 0"**, not yet attributed |

**Attribution (profile, 2026-11-08):**
- **Allocation:** 96 % is `TcpSubscriptionLink.ReadUpToAsync`, an engine-side async state machine boxed per inbound read
  ([#1623](https://github.com/Log2n-io/Typhon/issues/1623)). SHARD's share is negligible. At 50 bots the process allocates ~14 KB/tick.
- **p99:** not load-driven and not replication. At 50 bots tick p50 is 0.44 ms, while "p99" still reaches 5–33 ms with the subscriptions
  track at 0.2 ms. STATS `tick.p99` covers a 1 s window of ~30 samples, so it is effectively that second's slowest tick (reported to
  mmo-typhon). **Closed (window #14, mmo-typhon's ETW trace):** the spikes were the box's degraded scheduling. On a fresh boot tick p99 is
  2.31 ms (15 slow ticks in 121 s), so **AC4 tick p99 passes**. Method: re-measure perf on a freshly booted box, since scheduling degrades
  over uptime.
- **AC3 exact:** `--ac3` asserts MOTOR's `MotorQuery.Overlap` ≤ 1 mm after every step (`Wedged` steps counted apart). `Depenetrated` (~1 %)
  is expected (mmo-motor): a push-out after float32 rounding along walls.

**After #1624 (merged 74f069b4):** steady-state allocation is ~3.0 KB/tick at 500 bots (−98 %) and ~4.7–6.4 KB/tick at 2 048 (−97 %), with gen0
flat. The residual types (Int64[], boxed integers, ComponentTable[], Comparison<FenceWorkItem>, PooledEntityList, one closure) are all engine-side,
passed to mmo-typhon as low priority. AC3 is unchanged: 0 overlap > 1 mm, 0 wedged, 0 under the terrain. Spawn now accepts only overlap-free spots;
before that fix, bodies spawned inside buildings stayed wedged.

**Window #15 (2026-11-08, after #1632 and the engine's fence allocation fixes, shipped default 0.5 m with band tolerance, no reboot):**
- 500 bots: allocation **~0.6 KB/tick**; tick p50 1.25 ms, p99 1.6–1.9 ms; ~5.0–5.3 KB/s per client at ~295–340 held (~15.6 B/s per
  held entity), 0.55–0.57 segments per entity per second; AC3 0 / 0 / 0, 0 dropped inputs.
- Straight walkers (frame-paced BOTRS, rule 3 deleted): every steady tick is exactly 0.2 m. Steady motion sends only the 5 s heartbeat,
  which now carries the exact velocity (#1632 fine scale) and so corrects nothing. A reversal costs ~3 segments (the settled-velocity refit).

**p99 repro (quiet box, for the ETW trace):**

```bash
dotnet run --project demo/MMORPG/SHARD/Mmorpg.Shard -c Release -- --port 5450 --bot-tokens 500 bots.txt &
dotnet run --project demo/MMORPG/BOTRS/Mmorpg.Botrs -c Release -- --tokens bots.txt --endpoint tcp://127.0.0.1:5451 --seconds 120
```

The bot log prints the engine's tick p50/p99 and track p99 every 5 s. The shard prints allocation per tick and the AC3 counters.

## 10. Open points

1. ✅ **Heading** is built (`ArchetypeProjectionBuilder.Heading`); #1613 was closed as filed in error.
2. **Catalog without `Start`** (§4): verify at step 1.
3. Profile radii 160/176 (player), 64 (bot): placeholders until the checkpoint.
4. ✅ `Mmorpg.Motor.Ecs` (mmo-motor) owns the `Mover` and `InputRing` components, `MotorStepSystem`, the input rule and
   its golden; SHARD decodes `MoveCmd`, loads `MotorWorld`, supplies `doorsOpen`, and registers the system.
