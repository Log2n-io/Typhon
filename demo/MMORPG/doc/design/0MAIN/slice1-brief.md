# Slice 1: "walk in the world with others" (brief + wave-0 scaffold plan)

**Date:** 2026-11-07 · **Author:** `mmo-main` · **Status:** brief for Loïc's go
**Why now:** TERRA (M5 ✅), MOTOR (M5 ✅), DUNGN, AVATR, ASSET and DYNTR answered their questions. The next risk is the
game loop on Typhon, which is what the demo exists to prove. Nothing server-side exists yet.

## 1. The slice

Several players and a few hundred bots walk the TERRA world together. A Typhon-backed server ticks MOTOR, clients
predict and reconcile, and the world streams from the baked bundle.

| In | Out (later slices) |
|---|---|
| One realm, one shard process, Typhon engine | Dungeons/instances, realms (#1050) |
| Login stub (name → session), spawn at a town | Accounts, characters, persistence beyond position |
| Movement: client input → server MOTOR tick → state replication; client prediction + reconciliation (D8, R4) | Combat, skills, items, NPC AI beyond wandering |
| Client: TERRA streaming, AVATR hero + remote players (crowd tiers, option C), third-person camera, debug HUD | Real UI (UIKIT), VFX, audio |
| Bots: N wanderers through the real protocol (BOTRS, never SHARD internals) | Brain bots, quests |
| Local run (one machine, LAN optional) | S3/CloudFront delivery (A5 parked), cloud hosting |

## 2. Modules and owners

| Module | Owner (session) | Slice-1 content |
|---|---|---|
| Scaffold (wave 0) | `mmo-main` | §4, before anyone else starts |
| SHARD + GATES skeleton, NETWK | `mmo-shard` (new) | Shard host on Typhon: tick loop, player/bot entities, MOTOR adapter system (`Mmorpg.Motor.Ecs`, R2), spatial interest, replication. NETWK: wire contract generated C# + TS (R6), input/state messages, over Typhon.Protocol / Subscriptions and Typhon.Client.TypeScript |
| CLINT (minimal) | `mmo-clint` (new) | Web app composing TERRA's streamer and renderer, AVATR's character layer on RENDR, MOTOR TS prediction, NETWK TS client, camera, HUD |
| MOTOR | `mmo-motor` | `Mmorpg.Motor.Ecs` adapter with mmo-shard; TS prediction API for CLINT |
| AVATR | `mmo-avatr` | Characters on RENDR as a package CLINT consumes (the lab stays as the R8 page); remote-player animation from replicated velocity/facing |
| BOTRS (minimal) | `mmo-shard` | Headless wanderers through NETWK C# |
| TERRA | Loïc + `mmo-terra` | Bundle served statically; library unchanged |

Reference, read-only: `demo/SwgTatooine` (swgclient's) for what worked and what broke with Typhon: push vs pull
replication, GC in ticks and polled endpoints, the TIME_WAIT wall with many bots, in-tick writes (`WriteInTick`).

## 3. Acceptance criteria

1. **Walk together:** 2 browsers + 500 bots in one realm. Each client sees the others move smoothly at their tier, and
   its own hero responds with no visible input lag (prediction).
2. **Authority:** the server position is the truth. Reconciliation corrections ≤ 1 cm p99 on a clean LAN (same MOTOR
   bytes both sides), and snaps are visible only under injected packet loss or latency.
3. **No penetration:** server-side, 0 players/bots under the terrain or inside a solid over a 30 min soak (MOTOR's
   invariants, now live).
4. **Server cost** (one checkpoint at the end, per Loïc's perf rule): tick time p50/p99 at 500 and 2 048 bots, GC
   allocation per tick ≈ 0 in steady state, bytes/s per client.
5. **Rules:** R1–R10 hold; `check-deps.py` passes; T1 suites < 2 s per module, T2 adapter tests < 10 s.
6. **Runs from one command each:** shard host, client dev server, bot runner.

## 4. Wave-0 scaffold (mmo-main, first)

Mostly mechanical. It turns standalone prototype folders into one repo layout.

1. `Directory.Build.props` (shared settings, analyzers), `Mmorpg.slnx` with every project, one `.slnf` per module.
2. `KERNL` (ids, time as parameter (R9), result types, no mutable statics (R5)) and a `CODEX` skeleton (codegen source
   → C# + TS, R6), only what slice 1 uses.
3. Client npm workspace `client/` with packages for the TS sides of RENDR, AVATR (core + character layer), MOTOR, the
   TERRA reader/streamer and the ASSET reader, consumed by CLINT (`demo/MMORPG/CLINT/`, decided 2026-11-07) and the existing labs. No code moves
   beyond packaging. Labs keep working.
4. `scripts/check-deps.py` enforcing the §5 dependency table (with MOTOR's adapter exception), in the module test
   runner.
5. The module doc template, and the registry rows for the new sessions.
6. AC: everything builds and every existing suite passes from the new layout; labs and viewers still run; check-deps is
   green.

## 5. Order

1. Wave 0 (mmo-main).
2. In parallel:
   - mmo-shard: design doc (tick, entities, replication model, wire contract) for approval;
   - mmo-clint: design doc (composition, streaming, camera, prediction loop);
   - mmo-avatr: package its character layer.
3. Build. MOTOR's Ecs adapter comes first, so the server ticks real movement early.
4. Soak + the single perf checkpoint, then report.

## 6. Budget rules

Loïc is cutting token spend: three new or woken sessions at most (shard, clint, plus motor/avatr on demand). Plan
before code. One review per session at the end. No perf series beyond §3.4. Short reports.
