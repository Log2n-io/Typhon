#!/bin/sh
# DUNGN M5 series (D17 / D21).
#
#   sh perf/m5.sh window [--smoke|--dry]   browser series — ONLY inside a perf window announced by mmo-main (D22: ≤ 10 min);
#                                    --dry runs it in full outside a window to measure its wall time (not evidence);
#                                    ONLY=lights (or walk-fp, walk-tp, merge0, merge1) runs one series
#   sh perf/m5.sh gen [--force]      CLI generation series — OUTSIDE windows, when the CPU is calm (checked, recorded)
#
# Prerequisites for `window` (checked): asset serve on 5300; DUNGN host on 5320 started with the pinned catalogue
# (`dotnet run --project src/Mmorpg.Dungn.Host -c Release -- --CatalogueVersion 50`); the PRODUCTION viewer on 5321
# (`npm run build && npx vite preview`, never the dev server: an edit must not reload the page mid-run). No other viewer
# tab or Playwright browser open. Results: DUNGN/generated/m5/*.json, plus the wall time of each invocation.
#
# Window budget (D22 amended, ≤ 10 min wall clock including browser start-up): 4 s windows after 2 s warm-up, the GPU pass
# only where GPU cost is the question (lights, merged vs instanced), the state pass only for merged vs instanced.
# Dry run 2026-11-06 on perf-trace 0.6.7 (GPU / state passes untraced): 184 s total (was 557 s on 0.6.5).
#   walk-fp   sizes S/M/L        gate                  1 pass   × 3 steps    30 s
#   walk-tp   sizes S/M/L        gate                  1 pass   × 3 steps    30 s
#   lights    0 / 8 / 16 (L)     gate + gpu            2 passes × 3 steps    53 s
#   merge0/1  L, whole dungeon   gate + gpu + state    3 passes × 1 step     33 s + 34 s
set -euf  # -f: no globbing (probe expressions contain ? and [])
cd "$(dirname "$0")/.."
DUNGN=$(pwd)
PT="$DUNGN/../tools/perf-trace/perf-trace.mjs"
OUT="$DUNGN/generated/m5"
mkdir -p "$OUT"
WHAT=${1:-}
FLAG=${2:-}
CAT_VERSION=${CAT_VERSION:-50}   # pinned: every series on one catalogue (50: colliders, opening parts, sills, publish gate)
SEED=${SEED:-7}
SIZE=1920x1080
now() { node -e "console.log(Date.now())"; }

case "$WHAT" in
gen)
  case "$FLAG" in ''|--force) ;; *) echo "gen: unknown flag '$FLAG' (--force)" >&2; exit 2 ;; esac
  # CPU-only C#: needs a quiet CPU, not a window. Refuse when the machine is busy (unless --force), record the load.
  load() { powershell.exe -NoProfile -Command '[math]::Round(((Get-Counter "\Processor(_Total)\% Processor Time" -SampleInterval 1 -MaxSamples 3).CounterSamples | Measure-Object -Property CookedValue -Average).Average)' | tr -d '\r'; }
  BEFORE=$(load)
  echo "CPU before: $BEFORE %"
  case "$BEFORE" in ''|*[!0-9]*) echo "could not read the CPU load ('$BEFORE')" >&2; exit 1 ;; esac
  if [ "$BEFORE" -gt 15 ] && [ "$FLAG" != "--force" ]; then echo "CPU busy (> 15 %): not a calm machine; retry later or --force" >&2; exit 1; fi
  rm -f "$OUT/gen.json" "$OUT/gen.machine.json"  # never pair a stale result with a fresh machine record
  T0=$(now)
  RC=0
  dotnet run --project src/Mmorpg.Dungn.Cli -c Release -- batch --tiles kit --catalogue ../ASSET/build/assets \
    --catalogue-version "$CAT_VERSION" --preset all --seeds 300 --reps 5 --out "$OUT/gen.json" || RC=$?
  # 0 = all pass, 2 = a failing seed (still data); anything else is a crash or a usage error.
  if [ "$RC" -ne 0 ] && [ "$RC" -ne 2 ]; then echo "gen: batch failed (exit $RC)" >&2; exit 1; fi
  AFTER=$(load)
  printf '{"cpu_before_pct": %s, "cpu_after_pct": %s, "wall_s": %s, "window": false, "note": "CLI series, outside a perf window, calm-CPU check"}\n' \
    "$BEFORE" "$AFTER" "$(( ($(now) - T0) / 1000 ))" > "$OUT/gen.machine.json"
  cat "$OUT/gen.machine.json"
  ;;

window)
  # Validate before anything runs: a typo must never start the real evidence pass (it would overwrite the results).
  case "$FLAG" in ''|--smoke|--dry) ;; *) echo "window: unknown flag '$FLAG' (--smoke | --dry)" >&2; exit 2 ;; esac
  case "${ONLY:-all}" in all|walk-fp|walk-tp|lights|merge0|merge1) ;; *) echo "ONLY='$ONLY': one of walk-fp walk-tp lights merge0 merge1" >&2; exit 2 ;; esac
  if [ "$FLAG" = "--smoke" ]; then
    TIMING="--duration 1 --warmup 1"; GPU=""; STATE=""; TAG="-smoke"
  elif [ "$FLAG" = "--dry" ]; then
    # Full timings and passes outside a window: measures the wall time only, never evidence.
    TIMING="--duration 4 --warmup 2"; GPU="--gpu-pass"; STATE="--state-pass"; TAG="-dry"
  else
    TIMING="--duration 4 --warmup 2"; GPU="--gpu-pass"; STATE="--state-pass"; TAG=""
  fi
  p64() { node -e "console.log(Buffer.from(JSON.stringify({preset:'$1',theme:'keep',compactness:0,tiles:'kit'})).toString('base64url'))"; }
  check() { curl -s -o /dev/null -w '%{http_code}' "$1" | grep -q '^2' || { echo "not up: $1" >&2; exit 1; }; }
  check http://127.0.0.1:5300/catalogue.json
  check http://127.0.0.1:5320/api/params/schema
  check http://127.0.0.1:5321/
  # The host must serve the pinned catalogue: checked before the window is spent, not read back afterwards.
  SERVED=$(node -e "fetch('http://127.0.0.1:5320/api/generate',{method:'POST',headers:{'content-type':'application/json'},body:JSON.stringify({seed:'1',params:{preset:'small',tiles:'kit'}})}).then(r=>r.json()).then(j=>console.log(j.manifest.catalogue_version)).catch(()=>console.log('?'))")
  if [ "$SERVED" != "$CAT_VERSION" ]; then echo "host serves catalogue '$SERVED', expected $CAT_VERSION (--CatalogueVersion $CAT_VERSION)" >&2; exit 1; fi

  COMMON="--ready window.__dungn?.ready --probe window.__dungn.probe() --size $SIZE --label mmo-dungn $TIMING"
  SIZES="['small','medium','large'][\$v-1]"   # step 1/2/3 → preset (fits are re-done against instances afterwards)
  RECORD="--record ({pos:window.__dungn.pos(),probe:window.__dungn.probe(),catalogue:window.__dungn.manifest().catalogue_version,bundle:window.__dungn.manifest().bundle_id})"
  run() { # name, then perf-trace args; ONLY=<name> (e.g. ONLY=lights) runs one series
    NAME=$1; shift
    case "$NAME" in ${ONLY:-$NAME}) ;; *) return 0 ;; esac
    T=$(now)
    node "$PT" "$@" --out "$OUT/$NAME$TAG.json" > /dev/null
    echo "$NAME: $(( ($(now) - T) / 1000 )) s"
  }
  T0=$(now)
  run walk-fp --url "http://127.0.0.1:5321/?seed=$SEED&p=$(p64 small)&view=fp&walk=fp&lights=8" $COMMON $RECORD \
    --setup "window.__dungn.regenerate('$SEED', {preset: $SIZES})" --series 1,2,3
  run walk-tp --url "http://127.0.0.1:5321/?seed=$SEED&p=$(p64 small)&view=tp&walk=tp&lights=8" $COMMON $RECORD \
    --setup "window.__dungn.regenerate('$SEED', {preset: $SIZES})" --series 1,2,3
  # Lights: first person standing at the entrance of the large dungeon, so only the light count varies between steps.
  run lights --url "http://127.0.0.1:5321/?seed=$SEED&p=$(p64 large)&view=fp&lights=8" $COMMON $RECORD $GPU \
    --setup "window.__dungn.setLights(\$v)" --series 0,8,16
  # D21: the whole large dungeon in view (every level), thin instances vs structure merged per level.
  for MERGE in 0 1; do
    run "merge$MERGE" --url "http://127.0.0.1:5321/?seed=$SEED&p=$(p64 large)&view=orbit&lights=8&merge=$MERGE" $COMMON $RECORD $GPU $STATE \
      --setup "window.__dungn.frameAll()"
  done
  echo "window total: $(( ($(now) - T0) / 1000 )) s → $OUT"
  ;;

*)
  echo "usage: sh perf/m5.sh window [--smoke] | gen [--force]" >&2
  exit 2
  ;;
esac
