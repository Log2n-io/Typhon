# DYNTR — dynamic terrain prototype (city stamps + worn paths)

**Owner:** `mmo-dungn`, coordinated by `mmo-main`
**Date:** 2026-11-07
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
| **D1** Stamp tool | Flatten stamps (circle, rounded rect), fold in (order, id); placement rules (max \|Δy\|, falloff slope, count, water rule, road rule) as live parameters; dirty set = stamp bounds + TERRA's `OverlayReachM`; per-chunk revisions; immutable `chunks/<cx>_<cz>@<rev>.bin`; editor places / moves / removes, refetches dirty chunks, re-uploads tiles | Seams bit-identical on edited chunks (heights, water, ground colour, AO/horizon); removing every stamp ⇒ sha == base; **hydrology bytes (water posts, wet bits) unchanged under every accepted stamp**; no prop inside inner, \|y − surface\| ≤ 1 mm in falloff; walk sampler on edited triangles ≤ 1 mm vs collision; falloff slope ≤ limit at every edited facet, violating stamps rejected; re-bake ms per stamp measured | 🔄 ask A landed (TERRA, 2026-11-07) |
| **D2** Wear simulator | Sparse 2 m tiles; walkers (road followers, POI-to-POI, wanderers), N 0…4 096, time ×1…×10 000; kernel deposit (live width, mounts heavier); decay with hysteresis, 4 states with hysteresis bands; demo / live profiles; state-change scan → revisions; 2-bit tiles over HTTP | Monotonic state ladder; no flicker at band edges; forms and fades within each profile's times (both profiles); deterministic per seed; measured at N = 2 048: increments/s, CPU ms/s, tile bytes, revisions/min, client bytes/min | ✅ 10 wear tests (forms: demo 10–15 min, live 2–3 h with trampled at 12–30 min; fades: demo 1–2 h, live 3–7 days; no flicker; no path below break-even traffic; deposit independent of tick rate ±2 %; deterministic; wear only on land). N = 2 048 at ×1, live, scans every 30 s, 16 km seed 1 (Debug build): 2 290 deposits/s, 6 430 cell writes/s, **21 ms CPU per s**, 32 tiles after 3 min, revisions 45/min, client ≤ 184 KB/min at 2 bits (720 KB/min at u8) if every changed tile is in view; tiles 4 KB (2-bit) / 16 KB (u8). Server memory 13 B/cell (208 KB/tile: f32 value + f32 time for exact lazy decay + published snapshot) — a u8.8 value + scan-epoch time would make it 4 B/cell if it matters at scale |
| **D3** Wear rendering (stopgap) | DYNTR overlay pass over LOD 0–1 blending ground → trampled → earth → packed dirt; grass/bush hidden where rank < f(wear) | Recording of paths forming and fading with grass thinning; draws +≤ 2; CPU ≤ 0.2 ms/frame | |
| **D4** Wear sinks ground | — | — | ⏸️ cancelled: Loïc decided wear stays appearance-only (Q4, 2026-11-07) |
| **D5** Report + review | Bytes, rates, re-bake cost, shots, recording; one high-effort review | Findings fixed and reported | |

## TERRA asks (batched, to `mmo-terra`, `mmo-main` in copy)

| Ask | What | Status |
|---|---|---|
| A | Public bake entry with a terrain overlay. Binding: null overlay ⇒ identical bytes; public `OverlayReachM`; overlay = pure function of global coordinates and sees per post water state/level and road bed. Shape is TERRA's call | ✅ landed 2026-11-07: `ITerrainOverlay`, `PostContext`, `plan.WithOverlay`, `OverlayReachM` (210 m at defaults), `OverlayDirtyChunks` (reach + every chunk of a touched POI pad); TERRA enforces the water rules |
| B | Per-instance visibility hook in the prop layer (grass thinning) — only if D3 needs it | not sent |
| C | Wear in TERRA's per-cell surface layer (D25), retiring DYNTR's overlay pass | after D3 |

## Notes

- Building DYNTR builds TERRA's projects into their own `bin/obj` (ProjectReference). Harmless while nobody runs TERRA's host from
  `bin/Debug` during a DYNTR build; flagged to `mmo-main`.
