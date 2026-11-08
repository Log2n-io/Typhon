# DYNTR — dynamic terrain prototype (city stamps + worn paths)

**Owner:** `mmo-dungn`, coordinated by `mmo-main`
**Date:** 2026-11-07
**Status:** ⏸️ paused by Loïc, re-prioritisation (2026-11-07): see **Resume here** below; before that ✅ accepted by `mmo-main` (2026-11-07): D0–D3 and D5 done, D4 cancelled (wear stays appearance-only). The wear overlay
is a stopgap until TERRA's per-cell surface layer (D25, ask C) draws wear in the terrain shader. Uncommitted, for Loïc's review.

**Resume here (paused 2026-11-07)**
1. Ask C: when TERRA's per-cell surface layer (D25) lands, write wear into it (u8 per 2 m cell, 128², row-major z-outer, `tiles/<cx>_<cz>@<rev>.u8`) and retire DYNTR's overlay pass. Nothing else is open (D4 cancelled by Loïc).
2. DYNTR/web no longer typechecks against current TERRA: `@terra/render/roads` was removed (roads became the D25 terrain layer), and PanelCallbacks needs `waterDetail`. On resume, move to the @mmorpg/terra package (world view, loadManifest, decodeChunk) instead of aliasing TERRA's sources.

**Design:** [`rnd-dynamic-terrain.md`](../doc/design/0MAIN/rnd-dynamic-terrain.md) (the R&D note is the design; §5 = this plan, §6 = Loïc's decisions), D24, D25
**Consumes:** TERRA's library (`Mmorpg.Terra`) and host (`PlanCache`) through their public API; TERRA's web modules read-only through
the `@terra` Vite alias (mmo-main 2026-11-07: an alias, never a copy — a copy is a twin that drifts, R3/R4). Never edits TERRA.

## Layout

```
DYNTR/
  Dyntr.slnx
  src/Mmorpg.Dyntr/         stamps (model, fold, rules), wear field — pure, tested
  src/Mmorpg.Dyntr.Host/    :5330 — TERRA's API shape + chunks/<cx>_<cz>@<rev>.bin + /api/dyntr/*
  src/Mmorpg.Dyntr.Tests/   NUnit
  web/                      :5332 (5331 is taken on this machine) — TERRA renderer + stamp tool + wear view
  img/                      evidence
```

Run: `dotnet run --project src/Mmorpg.Dyntr.Host` (asset serve on 5300 for KayKit props; `DYNTR_PROPS=placeholder` for boxes),
then `npm run dev` in `web/`. Same seed + params as TERRA's host ⇒ same bundle id and the same base bytes.

## Decisions taken as given

| Topic | Rule | Source |
|---|---|---|
| Wear cells | 2 m, 128 × 128 u8 per 256 m chunk, sparse | Loïc 2026-11-07 |
| Wear data | u8 per 2 m cell, shaped to drop unchanged into TERRA's per-cell surface layer (D25); DYNTR's overlay pass is a stopgap until that layer exists | D25, mmo-main |
| Wear profiles | **demo**: forms in 10–15 min with ~20 walkers, fades in 1–2 h. **live**: forms in 2–3 h of steady traffic (trampled at ~20 min), fades in 3–7 real days. Both selectable live | Loïc 2026-11-07 |
| Wear geometry | Appearance-only, never sinks the ground | Loïc 2026-11-07 (Q4) |
| Water vs stamps | THE rule: inner never covers water cells; `target_y ≥ water level + 0.5 m`; the falloff stops at the water edge (never changes water posts). "Forbidden" kept as a toggle | Loïc 2026-11-07 |
| Roads vs stamps | Default: road beds win (road cells excluded from inner); "stamp absorbs the segment" is a live toggle | mmo-main 2026-11-07 |
| Determinism | Stamp fold uses only `+ − × / sqrt` (rect orientation stored as a unit vector, never an angle at bake time), computed in double, rounded to f32 once — like TERRA's height path | TERRA README §3, D4 |

## Milestones

Status: ✅ done, 🔄 in progress, ⏸️ blocked (reason given); kept current in the same change as the work.

| # | Deliverable | Acceptance criteria | Status |
|---|---|---|---|
| **D0** Skeleton | Projects, host on TERRA's public API, web app composing TERRA's modules through `@terra` | `dotnet build` + `npm run build` clean; the editor streams the unedited world from the DYNTR host with no console error; every chunk of a 1 km world served by DYNTR is sha-identical to `WorldGenerator.BakeChunk` | ✅ 6/6 tests; streaming 132 chunks, 0 console errors (`img/d0-stream.png`); stamp geometry (distance, smoothstep, bounds) tested ahead of D1 |
| **D1** Stamp tool | Flatten stamps (circle, rounded rect), fold in (order, id); placement rules (max \|Δy\|, falloff slope, count, water rule, road rule) as live parameters; dirty set = stamp bounds + TERRA's `OverlayReachM`; per-chunk revisions; immutable `chunks/<cx>_<cz>@<rev>.bin`; editor places / moves / removes, refetches dirty chunks, re-uploads tiles | Seams bit-identical on edited chunks (heights, water, ground colour, AO/horizon); removing every stamp ⇒ sha == base; **hydrology bytes (water posts, wet bits) unchanged under every accepted stamp**; no prop inside inner, \|y − surface\| ≤ 1 mm in falloff; walk sampler on edited triangles ≤ 1 mm vs collision; falloff slope ≤ limit at every edited facet, violating stamps rejected; re-bake ms per stamp measured | ✅ 10 stamp tests (8 km seed 2) + 1 TS check: seams bit-identical over 4 edited chunks meeting at a corner (heights, ground colour, AO, horizon, water); removing every stamp ⇒ every chunk back to revision 0, sha == a fresh base bake; hydrology (wet bits, water levels) unchanged; no scatter instance in inner (all 10 scatter classes), contact ≤ 1 mm in falloff; falloff slope: a 56° bank rejected, the 40 m falloff version passes with every changed facet ≤ 35° or no steeper than before; max Δy enforced; water: inner on a lake rejected, target below level + 0.5 m rejected (TERRA's bordering level = the lake's), forbidden mode refuses any water in reach; roads win by default (road post unchanged), absorb toggle flattens it, toggling live re-bakes; moving keeps untouched chunks' revisions; surface paint inside inner only; walk sampler (TERRA's `sampleGround`) vs collision on a stamped chunk: 10 000 points ≤ 1 mm. Validation runs on the bytes the edit actually baked, against what is published (a stamp is judged on what IT changes). Live (16 km seed 1): place → +3.00 m at the centre, remove → base height exactly; 9 dirty / 2 changed chunks; **re-bake ~80 ms per stamp warm (Release), ~1 s cold** incl. the base bakes; editor round trip < 1 s, refetch via `chunkUrlFor` + `reload` with no hole (`img/d1-before/after/after-gizmo/removed.png`) |
| **D2** Wear simulator | Sparse 2 m tiles; walkers (road followers, POI-to-POI, wanderers), N 0…4 096, time ×1…×10 000; kernel deposit (live width, mounts heavier); decay with hysteresis, 4 states with hysteresis bands; demo / live profiles; state-change scan → revisions; 2-bit tiles over HTTP | Monotonic state ladder; no flicker at band edges; forms and fades within each profile's times (both profiles); deterministic per seed; measured at N = 2 048: increments/s, CPU ms/s, tile bytes, revisions/min, client bytes/min | ✅ 10 wear tests (forms: demo 10–15 min, live 2–3 h with trampled at 12–30 min; fades: demo 1–2 h, live 3–7 days; no flicker; no path below break-even traffic; deposit independent of tick rate ±2 %; deterministic; wear only on land). N = 2 048 at ×1, live, scans every 30 s, 16 km seed 1 (Debug build): 2 290 deposits/s, 6 430 cell writes/s, **21 ms CPU per s**, 32 tiles after 3 min, revisions 45/min, client ≤ 184 KB/min at 2 bits (720 KB/min at u8) if every changed tile is in view; tiles 4 KB (2-bit) / 16 KB (u8). **Release: 2.7 ms CPU per s** at N = 2 048 ×1 (2 240 deposits/s); 51 ms/s at ×60. Server store (mmo-main 2026-11-07): u8.8 value + u16 last-write time in decay quanta per cell (4 B) + 2-bit state + the published u8 copy deflated per tile ⇒ **measured 4.29–4.31 B/cell**; exact-decay reference vs compact ≤ 1 u8 step at publish (4 cases, both profiles, scans 10 s…3 000 s); worst case 16 km = 4 096 tiles ≈ 290 MB (≈ 352 MB if every published tile were incompressible), 64 km ×16; walked after 3 min live: 27 tiles = 1.9 MB. Walkers: shared meandering desire line per endpoint pair, no fording (rivers, lakes, sea), trail attraction (active walkers: lines lean onto worn ground, lanes merge — tested: fewer worn cells, more bare earth) |
| **D3** Wear rendering (stopgap) | DYNTR overlay pass over LOD 0–1 blending ground → trampled → earth → packed dirt; grass/bush hidden where rank < f(wear) | Recording of paths forming and fading with grass thinning; draws +≤ 2; CPU ≤ 0.2 ms/frame | ✅ recording `generated/evidence/d3-paths-form-fade.webm` (21 MB, not in `img/`) + `img/d3-*`: demo profile, 24 walkers, ×120: trails at 10 s (20 min sim) → merged earth trails at 90 s (3 h sim); abandoned: gone after ~2.1 h sim (≤ the profile's 1–2 h to grass + the scan step). Overlay = **+1 draw** (A/B 148 vs 147, same view), page CPU p50 unchanged (2.70 vs 2.70 ms); cubic B-spline sampling of the 2 m cells (no staircase), noise-broken edge, multiplied onto the lit terrain (keeps AO and shade); only on chunks with LOD-0 heights, rebuilt every 3 s and on tile changes. Thinning (TERRA B2 hook): a hand-walked trail through a grass patch hides 29 grass, 15 flowers, 1 bush on it (`img/d3-thin-on/off.png`); the simulated trails around the towns cross almost no grass (3 of 106 627 loaded grass instances stand on worn cells — town pads and farm rings carry none) |
| **D4** Wear sinks ground | — | — | ⏸️ cancelled: Loïc decided wear stays appearance-only (Q4, 2026-11-07) |
| **D5** Report + review | Bytes, rates, re-bake cost, shots, recording; one high-effort review | Findings fixed and reported | ✅ review (high, 2 agents: C# lib + host; tests + web) — every FACT finding fixed: compact store kept the sub-quantum remainder only per write, not per scan (live, 1 s scans never decayed) → epoch advances by the whole quanta applied, test over 6 days at 1 s / 10 s scans vs exact; \|Δy\| measured from the base (re-placing could ratchet it); non-finite values and unknown enums refused (NaN baked NaN heights); unknown client ids refused; tile keys bounds-checked (no aliasing); revisions start from a per-process base and a re-started wear field continues after the last one (no reused immutable URL); a tile back to grass is reported as revision 0, never published then dropped; wear loop catch-up clamped (0.25 s), walk endpoint bounded, scan log trimmed, hydrology checked both ways, walker fallback/infinite-loop fixed, wander legs dry-checked. Client: panel status hook, rules echoed by the host, world-switch races (bundle checks, generation counter, revisions cleared before setWorld), re-load on bundle loss, delayed re-reload for chunks in flight, poll overlap guard, 1-cell texture apron (no seam step), integer GPU hash, sliders post on release, gizmo visibility kept, no periodic rebuild (event-driven), texture disposed. Tests: assertions now prove their claims (empty-overlay sha, hydrology on a water site, inner had props before, b's chunks iterated, surface outside the paint, CellSlope on a known plane, publish set via values), shared 8 km plan, coarse-relief site search — 39 tests in ~1.3 min (was 32 in 2.7). Look pass (mmo-main 2026-11-07): `keep` stamps already read as meadow (`img/d1-after-keep.png`; the decal was TERRA's `town_ground` paint), paint edge now dithered into 40 % of the falloff (`img/d1-after-paint-dither.png`); trails: squared kernel, 1.5 m path, crisp noisy bands, bare earth only on the crest, absolute colours lit by the scene's sun + sky (`img/look-before/after-*.png`); the trampled halo fades out from the core instead of an even bright band (`img/look-after-halo.png`) |

## TERRA asks (batched, to `mmo-terra`, `mmo-main` in copy)

| Ask | What | Status |
|---|---|---|
| A | Public bake entry with a terrain overlay. Binding: null overlay ⇒ identical bytes; public `OverlayReachM`; overlay = pure function of global coordinates and sees per post water state/level and road bed. Shape is TERRA's call | ✅ landed 2026-11-07: `ITerrainOverlay`, `PostContext`, `plan.WithOverlay`, `OverlayReachM` (210 m at defaults), `OverlayDirtyChunks` (reach + every chunk of a touched POI pad); TERRA enforces the water rules |
| B | B1 streamer `chunkUrlFor` + `reload(cx, cz)` (no hole); B2 prop-layer `setThinning` + `invalidate` | ✅ landed 2026-11-07, both used |
| C | Wear in TERRA's per-cell surface layer (D25), retiring DYNTR's overlay pass | noted by mmo-terra, lands with its item 6; format fixed: u8 per 2 m cell, 128², row-major z-outer, `tiles/<cx>_<cz>@<rev>.u8` |

## Notes

- DYNTR builds Debug only into TERRA's `bin/obj` (ProjectReference; TERRA's host runs Release, mmo-main 2026-11-07). Release
  measurements build with `--artifacts-path generated/artifacts`, so TERRA's Release output is never touched.
- Dev endpoint `POST /api/dyntr/wear/{id}/walk {x0, z0, x1, z1, passes}` walks a straight trail by hand (screenshots, checks).
- Test suite: 32 tests, ~2.7 min Debug (8 km plans and the site search dominate).
- Known limits: removing a stamp is never refused, so it can expose a steeper falloff of a stamp under it (abandoning a city must
  always be possible); the wear overlay is lit by sun + sky but without TERRA's baked AO (D25 layer, ask C, removes the overlay);
  a painted stamp shows TERRA's per-cell `town_ground` look; wear on road beds is invisible under the ribbon (D25); a tile fetch
  can race the next scan (404, the client takes the next revision).
