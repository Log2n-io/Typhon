# MMORPG — module map

**Date:** 2026-11-06
**Status:** Draft — awaiting Loïc's review (gate before any per-module design or code)
**Owner:** `mmo-main` (conductor) — [session](https://claude.ai/code/session_01UCUest3i6T5SsjKASQzsuF) · registry §10
**Branch:** `feature/mmorpg`

> The first design document of the project. It names every module, draws the boundaries and the dependency graph, and fixes
> the rules that make concurrent, independent development possible. Each module then gets its own design document under
> `doc/design/<ID>/` before any of its code is written.

---

## 1. What we are building

A demo of Typhon as a real-time world engine: an MMORPG at the crossroads of **Star Wars Galaxies** (skill boxes, many
professions, player crafting and economy, player cities) and **World of Warcraft** (readable combat, dungeons, quests).
Low-poly fantasy, built from the CC0 **KayKit collection** (25 packs, ~4 500 glTF; shared 23-joint `Rig_Medium` /
`Rig_Large`, ~165 animation clips, one gradient atlas per pack). Not a commercial product.

Topology (agreed): **one seamless continent on one server**, dungeons and interiors as instanced **realms** (Typhon
Epic #1050), browser client.

## 2. Lessons from SWG Tatooine that shape this map

Measured on `demo/SwgTatooine` (2026-11-06):

| SWG fact | Consequence here |
|---|---|
| `SimBridge`: 40 partial files, ~23 K lines hold every system body; client `client-app.ts` 6.4 K lines | Gameplay rules live in **pure libraries**; the server only composes their ECS adapters (§4, rule R2) |
| 155 tests boot `new TatooineSim` = real database + world generator; ~100 s single process; 70 fixtures `[NonParallelizable]`; ~110 mutable statics | Rules are tested **without Typhon and without a world**; no mutable statics (R5); test tiers with budgets (§6) |
| Bot brain could not reuse server AI (reads ECS spans + global tables); `BotBrain` 2.6 K + `BotSwarm` 3.3 K lines mixing network, economy and decisions | One decision framework (`MINDS`) written against a **perception interface**; bots = network adapter + persona (`BOTRS`) |
| Terrain hash, city path, city table duplicated C#/TS (3 copies of the city table) held together by golden files | Generators run in C# only and **ship baked data** to the client; one TS twin allowed (movement, R4) and it is pinned by golden vectors |
| Wire field `"Realm"` vs `"realm"`: "nothing fails, the behaviour just never happens"; state on two channels (48 commands + 43 JSON endpoints) | Commands/events declared once in a schema, **code-generated** for C# and TS (`NETWK`); one channel policy |
| Bots link a server source file; tests reference Server+Bots+Dashboard; bench and server share one exe | Strict project references only along the dependency graph (§5), enforced by a script |
| Docs rotted by appended amendments; README omitted 2 of 8 projects | One doc per module, rewritten not appended; the module table here is checked against the folders |
| Asset pipeline (blender-models): colliders without roles, pick = movement collider | `ASSET` descriptors carry collider **roles** and separate pick shapes. Revisions stay hand-bumped integers (Loïc), guarded by the publisher refusing new bytes under a published name |

## 3. Module list

IDs are five letters, uppercase in prose, PascalCase in code (`TERRA` → `Mmorpg.Terra`). Layers are explained in §4.

| ID | Name | Layer | Responsibility (one line) | Ships |
|---|---|---|---|---|
| **KERNL** | Kernel | 0 | Shared primitives: ids, splittable deterministic RNG, hashing, math/geometry, game time, result/error types | lib |
| **CODEX** | Game data | 0 | Authored content format + loader + validator (items, skills, creatures, loot, quests…); TS types generated | lib, `codex` CLI (validate, dump) |
| **NETWK** | Wire contract | 0 | Commands, events, replicated component shapes declared once; C# + TS codegen on top of Typhon Subscriptions | schema, generator, C#/TS packages |
| **ASSET** | Asset pipeline | 1 | KayKit → curated, optimized GLB + descriptors (colliders with roles, sockets, LODs, footprints), catalogue, release/fetch; runtime catalogue readers (C# + TS) | Python/Blender jobs, `asset` CLI, readers |
| **TERRA** | World generator | 1 | Layered procedural continent: elevation, climate/biomes, water, POIs (towns, lairs, fortresses), roads, zones, vegetation/prop scatter; outputs a chunked **world bundle** | lib, `terra` CLI, web viewer |
| **DUNGN** | Dungeon generator | 1 | Graph-first dungeon layouts (rooms, corridors, locks/keys, set pieces) mapped onto the Dungeon Pack tiles; outputs a **dungeon bundle** with spawn/loot/encounter slots | lib, `dungn` CLI, web viewer |
| **MOTOR** | Movement & collision | 2 | Kinematic character controller, collision queries against terrain heightfield + typed colliders; the only logic with a TS twin (client prediction) | lib (C#), TS package, golden vectors |
| **PATHS** | Navigation | 2 | Navigation over terrain + structures + dungeon bundles: coarse road/region graph + local grid/navmesh, path queries | lib |
| **SKILL** | Skills & professions | 2 | SWG-style skill boxes: fixed skill-point pool, basic/elite professions, XP types, prerequisites, unlocks (abilities, schematics, certifications, titles) | lib, `skill` CLI (tree dump, build planner) |
| **COMBT** | Combat rules | 2 | Stats, abilities, cooldowns/GCD, damage & mitigation, states/effects, threat, PvP flags, death; deterministic resolver | lib, `combt` sim CLI (balance runs) |
| **ITEMS** | Items & inventory | 2 | Item instances, stacks, containers, equipment slots/sockets, durability, binding, loot rolls | lib |
| **CRAFT** | Resources & crafting | 2 | SWG-like resources (spawning types with quality stats), harvesting, schematics, assembly/experimentation, factory runs | lib |
| **BUILD** | Structures & cities | 2 | Structure placement rules (footprint vs terrain/roads/zones), ownership, maintenance, player-city ranks and civic structures | lib |
| **QUEST** | Quests, missions, events | 2 | Data-driven objective graphs, procedural mission generation (POIs, dungeons), world-event scheduling, rewards | lib |
| **SPAWN** | Population director | 2 | Creature/NPC ecology: lairs, spawn budgets per region, respawn, difficulty by zone, despawn under load | lib |
| **CHARS** | Character record | 2 | One character = appearance + attributes + skills + inventory + standing; creation rules, name rules, aggregates, character sheet queries | lib |
| **SOCIL** | Social | 2 | Chat channels, groups, guilds, mail, friends | lib |
| **TRADE** | Economy | 2 | Vendors, bazaar/auction, player-to-player trade, money sinks | lib |
| **MINDS** | Decision making | 2 | One AI framework (utility scoring + HTN-style plans) over a perception interface; used by server NPCs and by bots | lib, trace viewer |
| **SHARD** | Game server host | 3 | ASP.NET Core + Typhon composition: realms, tick, loads world/dungeon bundles, registers every module's ECS adapter, replication, ops | exe |
| **GATES** | Accounts & sessions | 3 | Sign-up/login, tokens, rate limits, character select, admission/resume (extracted from SWG `Accounts/`) | lib |
| **RENDR** | Render core | 4 | Babylon.js foundation: scene shell, catalogue/asset loading, instancing, LOD, terrain chunk + scatter renderer, sky/day-night, water | TS package |
| **AVATR** | Character presentation | 4 | Modular character assembly (parts, colors, sockets), animation graph (layers, blend trees, additive), IK (feet, look-at, hand targets); character lab | TS package, lab app |
| **VISFX** | Visual effects | 4 | Ability/hit/environment effects (particles, trails, decals, flashes) driven by named effect ids; effect lab | TS package, lab app |
| **UIKIT** | RPG UI kit | 4 | Web UI components with an RPG skin: windows, action bars, tooltips, drag & drop slots, chat, minimap frame; gallery app | TS package, gallery app |
| **CLINT** | Game client | 4 | Composition: login, character select, world view, HUD; wires NETWK + RENDR + AVATR + VISFX + UIKIT + MOTOR | web app |
| **BOTRS** | Bot fleet | 4 | Separate server process: fleet runner + network adapter + personas/drives on top of MINDS (extracted fleet infra from SWG) | exe |
| **ADMIN** | Ops & GM tools | 4 | Dashboard, GM commands, live inspection (later) | web app |
| **INFRA** | Hosting & delivery | ops | Terraform (server, bots, S3 + CloudFront), Release → CDN asset sync, build-once/promote deploy, backup/restore on spot, status page, budgets | terraform, workflows, CLI |

Professions (**H**) are not a module: a profession is content — a skill tree in `SKILL`, abilities in `COMBT`,
schematics in `CRAFT`, structures in `BUILD` — authored in `CODEX` files. Brief mapping of the request:

| Request | Modules |
|---|---|
| A world | TERRA (+ ASSET, RENDR, PATHS, SPAWN) |
| B dungeons | DUNGN (+ ASSET, RENDR, QUEST) |
| C character | AVATR (look/anim/IK), MOTOR (controller), MINDS (NPC/bot control), CHARS |
| D UI | UIKIT, CLINT |
| E combat | COMBT, VISFX |
| F skill tree | SKILL |
| G character & inventory | CHARS, ITEMS |
| H professions | content across SKILL / COMBT / CRAFT / BUILD |
| I structures & cities | BUILD (+ TERRA zoning, CRAFT factories) |
| J events, quests, missions | QUEST |
| K bots | MINDS, BOTRS |
| L the rest | KERNL, CODEX, NETWK, GATES, SHARD, SOCIL, TRADE, SPAWN, PATHS, ADMIN |

## 4. Layers

```
L4  presentation & clients   RENDR AVATR VISFX UIKIT CLINT   BOTRS   ADMIN
ops hosting & delivery       INFRA  (no code references; deploys artifacts)
L3  hosting                  SHARD  GATES                    (+ each L2 module's .Ecs adapter)
L2  rules (pure)             MOTOR PATHS SKILL COMBT ITEMS CRAFT BUILD QUEST SPAWN CHARS SOCIL TRADE MINDS
L1  content generation       ASSET  TERRA  DUNGN
L0  foundation               KERNL  CODEX  NETWK
```

- **L0/L1/L2 never reference Typhon.** They are plain .NET libraries over plain types and spans. Tests run in
  microseconds, without a database, a world or a socket.
- **L1 is offline-capable:** generators run as CLIs, produce versioned bundles on disk, and are deterministic from
  `(seed, generator version, CODEX version, ASSET catalogue)`. The server loads bundles; the client streams them.
- **Each L2 module that has runtime state ships a second assembly `Mmorpg.<Id>.Ecs`**: Typhon components, archetypes
  and systems that call the pure library. That assembly is owned by the module's session, not by `SHARD`. This is what
  replaces `SimBridge`: `SHARD` composes adapters, it contains no gameplay.
- **L4 TypeScript packages** live in one npm workspace; each lab/viewer app depends only on the packages it shows.

## 5. Dependency graph

![Module dependency graph](../../diagrams/module-deps.svg)

*Source: [`doc/diagrams/src/module-deps.d2`](../../diagrams/src/module-deps.d2) — render with
`"/c/Program Files/D2/d2.exe" --theme 0 --layout elk doc/diagrams/src/module-deps.d2 doc/diagrams/module-deps.svg`.
Arrow = "depends on"; dashed = through an interface or bundle contract (fakeable). KERNL and CODEX edges omitted.*

Allowed references (transitively closed; anything not listed is forbidden and checked by `scripts/check-deps.py`, to
write in wave 0):

| Module | Depends on |
|---|---|
| KERNL | — |
| CODEX | KERNL |
| NETWK | KERNL, Typhon.Protocol / Subscriptions (C#), Typhon.Client.TypeScript (TS) |
| ASSET | KERNL (C# reader); TS reader standalone |
| TERRA | KERNL, CODEX (biome/POI tables), ASSET (catalogue: footprints, scatter sets) |
| DUNGN | KERNL, CODEX, ASSET (tile catalogue: sockets, footprints) |
| MOTOR | KERNL (+ reads TERRA heightfield and ASSET colliders through interfaces it owns). Exception (2026-11-07): the adapter project `Mmorpg.Motor.Sources` alone references the TERRA, ASSET and DUNGN readers; the core stays dependency-free |
| PATHS | KERNL, MOTOR (walkability), interfaces over TERRA/DUNGN bundles |
| SKILL | KERNL, CODEX |
| COMBT | KERNL, CODEX, `ISkillQuery` (SKILL) , `IEquipmentQuery` (ITEMS) |
| ITEMS | KERNL, CODEX |
| CRAFT | KERNL, CODEX, ITEMS, `ISkillQuery` |
| BUILD | KERNL, CODEX, `ITerrainQuery` (TERRA contract), ITEMS |
| QUEST | KERNL, CODEX, `IWorldQuery` (POIs), `IDungeonFactory` (DUNGN contract) |
| SPAWN | KERNL, CODEX, `IWorldQuery` |
| CHARS | KERNL, CODEX, SKILL, ITEMS |
| SOCIL, TRADE | KERNL, CODEX, ITEMS (TRADE) |
| MINDS | KERNL (perception and action are interfaces it owns) |
| `*.Ecs` adapters | their module + Typhon.Engine + NETWK |
| GATES | KERNL |
| SHARD | every `*.Ecs`, GATES, NETWK, TERRA/DUNGN bundle readers, ASSET reader (catalogue for MOTOR sources, 2026-11-07) |
| RENDR | ASSET (TS reader) |
| AVATR, VISFX | RENDR |
| UIKIT | — (pure UI) |
| CLINT | NETWK (TS), RENDR, AVATR, VISFX, UIKIT, MOTOR (TS), TERRA (TS world view), ASSET (TS reader) |
| BOTRS | NETWK (C#), MINDS, PATHS, MOTOR, CODEX — **never SHARD** |
| ADMIN | NETWK (TS), UIKIT |
| INFRA | no code references; consumes built artifacts (SHARD/BOTRS binaries, CLINT build, ASSET Release + catalogue) |

Cross-module calls go through **interfaces owned by the consumer** (`ISkillQuery` is declared where COMBT needs it and
implemented by SKILL's adapter) or through **contract types owned by the producer** (TERRA's bundle format). Either way
the dependency is on a small surface that a test fake can implement in a few lines.

## 6. Development efficiency rules

| # | Rule | Why |
|---|---|---|
| R1 | **One module = one folder, its own projects, its own tests.** `demo/MMORPG/<ID>/Mmorpg.<Id>[.Ecs\|.Cli\|.Tests]` + `client/packages/<id>` | `test-affected` and per-module solution filters (`.slnf`) build and test only what changed |
| R2 | **Rules are pure; adapters are thin.** An `.Ecs` system body is a loop that reads components, calls the library, writes components | SWG's 23 K-line SimBridge; rules become unit-testable |
| R3 | **Generators ship data, not code twins.** Client never re-runs TERRA/DUNGN; it streams baked chunks | SWG's C#/TS terrain hash twin + golden file |
| R4 | **One allowed C#/TS twin: MOTOR** (client prediction), pinned by shared golden vectors run by both test suites. Any other twin needs a decision record | Keep duplication visible and bounded |
| R5 | **No mutable statics.** Everything per instance, injected | SWG's ~110 statics forced `[NonParallelizable]` and process sharding |
| R6 | **Contracts are generated.** Wire (NETWK) and data (CODEX) produce C# + TS from one source; a typo is a compile error | SWG B1 `"Realm"` vs `"realm"` |
| R7 | **Test tiers with budgets — TOP PRIORITY (Loïc, 2026-11-08): coverage per second of test time is the metric.** T1 unit: pure, dependencies mocked or faked (a module never boots another module to test itself), **< 2 s per module suite, measured in Release** (`dotnet test -c Release`; Debug is ~4–10× slower and mislabels suites), run on every edit. T2 adapter (Typhon in-memory, tiny realm, < 10 s per module). T3 integration (whole stack: SHARD + real clients/bots) kept few and deliberate, nightly / pre-push. T4 soak (bots, manual). Slow or heavy cases (big bakes, corpora, soaks) carry `[Category("Slow")]` / a separate vitest project and never run in T1. 2026-11-08: TERRA split done (Release T1 2 s, 54 tests; 67 Slow); DUNGN's 1 m 43 s was measured in Debug, re-measure in Release on resume | SWG's suite took ~6 min unoptimised; the MMORPG is far bigger, and a 10 min wait per small feature is unaffordable |
| R8 | **Every L1/L4 module is runnable alone**: CLI and/or a Vite lab page (`terra-viewer`, `dungn-viewer`, `avatr-lab`, `visfx-lab`, `uikit-gallery`) | Iterate on one brick without client + server |
| R9 | **Time is a parameter.** Rules take `now`/`dt`; rate limits in ticks or injected clocks | SWG waits in wall-clock seconds were half its test time |
| R10 | **Docs per module, rewritten in place**, with a "Public API" section kept equal to the code | SWG doc drift |

## 7. Repository layout

```
demo/MMORPG/
  README.md
  Mmorpg.slnx                 all C# projects;  <ID>.slnf filters per module
  Directory.Build.props       shared settings, analyzers, dependency check hook
  doc/design/                 0MAIN/ (this README, decisions.md, prototypes.md), <ID>/README.md (+ NN-*.md only when a 2nd doc exists)
  doc/diagrams/               D2 sources (src/) + rendered SVGs
  KERNL/ CODEX/ NETWK/ ...    one folder per module (C# projects + module README);
                              ASSET/ holds the pipeline scripts, revisions and lock file
  content/                    CODEX data files (items, skills, creatures, quests…)
  client/                     npm workspace: packages/<id>, apps/<lab|viewer|game>
  scripts/                    check-deps.py, codegen, module test runner
```

**No asset bytes in the repository.** As in SWG: the published asset set is a deterministic zip attached to a GitHub
Release (authoritative, versioned, pinned by sha256 in a lock file); a local build or a fresh clone fetches it.
Distribution to browsers is §7.1.

### 7.1 Asset distribution (from SWG's hosting work, swg-aws-hosting 2026-11-06)

Volume changes the SWG answer: SWG ships a 15 MB set served by the game server; here we expect hundreds of MB.

| Concern | Decision |
|---|---|
| Authority | GitHub Release zip per asset version (deterministic, sha256 in lock) — unchanged from SWG |
| Delivery | **Private S3 bucket + CloudFront (OAC)** from day one. The game server never serves asset bytes |
| Origin | Client app **and** assets on the same CloudFront domain → no CORS (WebGL texture loads need it otherwise). `/ws`, `/auth` go straight to the server |
| Caching | Blobs named `<id>-<rev>`: `Cache-Control: public, max-age=31536000, immutable`, never invalidated. `index.html` + catalogue pointer: `max-age=60`; only `index.html` is invalidated |
| Compression | Inside the files (meshopt GLB + KTX2), served raw. No pre-brotli objects with `Content-Encoding` (CloudFront skips `model/gltf-binary`, stops at 10 MB; Accept-Encoding/cache-key mismatch) |
| Publish order | Release → verify sha256 → upload missing keys → immutable `catalogue-<N>.json` → pointer. SHARD announces the pinned catalogue version, so a rollout never breaks connected clients |
| Streaming | **No up-front download.** RENDR streams by world chunk and LOD from the catalogue; first-visit bytes drive both cost and bounce. ASSET must expose per-chunk/per-LOD granularity, TERRA's bundle must list the assets each chunk needs |
| Cost | S3 → CloudFront transfer free. Hundreds of MB per visitor exceeds the free plan (100 GB ≈ 300 visitors): plan on CloudFront Pro ($15/month, 50 TB) or PAYG (~$0.085/GB after 1 TB) |
| Local dev | Same layout served from disk by a dev static server (`asset fetch` unpacks the Release); no AWS needed to develop |

Hosting lessons carried into INFRA (design doc later): spot + local NVMe ⇒ backup/restore is a launch requirement;
server and bots in one AZ, bots target the private IP; build once, promote the same artifact; admin endpoints on loopback
only (reach via SSM); per-IP and global connection caps, abuse alarms; tag everything and budget on the tag; maintenance
page driven by a `status.json` on the CDN.

## 8. Sessions and coordination

- **`mmo-main` (conductor)** owns this map, `decisions.md`, cross-module contracts (interface signatures, bundle formats,
  NETWK schema), the dependency check and integration. Module sessions propose contract changes; the conductor accepts
  them.
- **One worker session per module (or small cluster)**, same worktree, writing only inside its module folder(s) and its
  `doc/design/<ID>/`. Shared files (`Mmorpg.slnx`, `Directory.Build.props`, `client/package.json`) are edited by the
  conductor only.
- Commits: each session commits only its own folder; the conductor sequences commits/pushes (one feature = one PR).
- A worker blocked on another module codes against the consumer-owned interface + a fake, and reports to the conductor.

### Waves

| Wave | Content | Sessions |
|---|---|---|
| **0** | Scaffold: folders, slnx, props, KERNL, CODEX skeleton, client workspace, RENDR shell (scene, camera, raw KayKit loader), `check-deps.py`, module doc template | conductor |
| **1** (requested) | TERRA (+ terra-viewer) · DUNGN (+ dungn-viewer) · AVATR (character lab) · SKILL (+ CODEX skill content) · ASSET (curation pipeline, Blender MCP) | 5 workers |
| 2 | MOTOR, PATHS, ITEMS, COMBT, CHARS, UIKIT, NETWK + SHARD/GATES skeleton (first walkable world), INFRA (S3 + CloudFront asset delivery first) | — |
| 3 | CRAFT, BUILD, QUEST, SPAWN, MINDS, VISFX, BOTRS, CLINT | — |
| 4 | SOCIL, TRADE, ADMIN, balance, scale | — |

Wave 1 is not blocked by ASSET: until curated GLBs exist, viewers read the raw KayKit glTF through an ASSET v0 catalogue
(path + id + measured bounds) generated from `C:\media\The Complete KayKit Collection v8`. The catalogue *format* is the
contract; the curated pipeline swaps the files behind it.

## 9. Decisions and open questions

Agreed decisions live in [`decisions.md`](decisions.md): terrain look (D1), topology (D2), world size (D3), coordinates
and precision (D4–D6), collision (D7–D8), combat model (D9), asset delivery (D10).

Still open:

1. **Client prediction (D11):** single MOTOR C#/TS twin pinned by golden vectors (R4, D4) vs C# → WASM in the browser.
   Deferred: too soon.
2. **Module granularity:** 29 modules is the target map; waves 2–4 can merge small ones (SOCIL+TRADE, SPAWN into QUEST)
   if you prefer fewer folders. Keep as is?
3. **Third-person camera in dungeons (Loïc, 2026-11-07, to test):** the kit gives 4 m levels (walls ~4 m, doorways
   2.94 m, one-cell corridors 4 m wide) for a 2.20 m character. A third-person camera may collide or squeeze in
   corridors, doorways and under ceilings. Test once a camera with collision exists (DUNGN's `tp` view, AVATR's play
   scene, later CLINT). Levers if it fails: double-height rooms, wider corridors, ceiling fade or cut-away in third person,
   camera zoom-in on collision.

## 10. Session registry

Every module README carries one line under its title: `**Owner:** <session> — [session](<link>)`. This table is the
full history (a module can have several owning sessions over its life). Links open only for the repository owner.

| Folder | Session | Link | Since | Role |
|---|---|---|---|---|
| `0MAIN` | `mmo-main` | [session](https://claude.ai/code/session_01UCUest3i6T5SsjKASQzsuF) | 2026-11-06 | Conductor: module map, decisions, contracts, coordination |
| `ASSET` | `mmo-asset` | [session](https://claude.ai/code/session_01UCUesuR1Hj7eNCNHrUVj6y) | 2026-11-06 | Asset pipeline (real module) |
| `TERRA` | `mmo-terra` | [session](https://claude.ai/code/session_01UCUesuC6QN1teD8sESJsNM) | 2026-11-06 | World generator prototype; first consumer of `RENDR` static multi-draw |
| `DUNGN` | `mmo-dungn` | [session](https://claude.ai/code/session_01UCUesvRrAUdaERQwoKWDFo) | 2026-11-06 | Dungeon generator prototype (⏸️ paused by Loïc 2026-11-07); also owns `DYNTR` (dynamic terrain prototype: flatten stamps + worn paths, `demo/MMORPG/DYNTR/`, from 2026-11-07) |
| `AVATR` | `mmo-avatr` | [session](https://claude.ai/code/session_01UCUestHmC75DWuUB3FNKFi) | 2026-11-06 | Character prototype (woken for slice 1: hero + crowd package); **steward of `RENDR`** (`@mmorpg/rendr`, static multi-draw core) until RENDR gets its own session (2026-11-07) |
| `MOTOR` | `mmo-motor` | — | 2026-11-07 | Movement & collision (wave 2): kinematic controller + collision queries, C#/TS twin pinned by golden vectors; brief [motor-brief.md](motor-brief.md) |
| `SHARD` | `mmo-shard` | — | 2026-11-07 | Slice 1: SHARD + GATES skeleton, NETWK, minimal BOTRS ([slice1-brief.md](slice1-brief.md)) |
| `CLINT` | `mmo-clint` | — | 2026-11-07 | Slice 1: game client (`CLINT/`) composing TERRA, AVATR/RENDR, MOTOR TS, NETWK TS |

