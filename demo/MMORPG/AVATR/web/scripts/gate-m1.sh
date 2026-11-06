#!/bin/bash
# AVATR M1 gate set (D17/D21/D22), run inside a perf window granted by mmo-main. One invocation per series; each series
# runs three passes (gating vsync on, --gpu-pass vsync off, --state-pass). Output: ../generated/gate-m1-*.json
#
# The lab is served as a PRODUCTION BUILD (vite build + vite preview on 5339), never the dev server: a source edit on
# the dev server hot-reloads the page and kills the run ("Execution context was destroyed", seen on the Mac).
# Needs: asset serve on 5300 (proxied by preview, same /assets path), tools/perf-trace installed.
#
# Usage: bash scripts/gate-m1.sh [series ...]   e.g. `bash scripts/gate-m1.sh near-direct` re-runs one series.
# Pending window set (~5 min): bash scripts/gate-m1.sh near-direct near-inst-lod1 near-inst-lod2 variety-inst-lod1 variety-inst-lod2
set -u
WEB="$(cd "$(dirname "$0")/.." && pwd)"
PORT=5339
cd "$WEB"
npx vite build --logLevel warn || exit 1
node node_modules/vite/bin/vite.js preview --host 127.0.0.1 --port $PORT --strictPort > ../generated/gate-preview.log 2>&1 &
PREVIEW=$!
trap 'kill $PREVIEW 2>/dev/null' EXIT
for _ in $(seq 1 60); do
  curl -s -o /dev/null "http://127.0.0.1:$PORT/" && break
  sleep 0.5
done

cd ../../tools/perf-trace
OUT=../../AVATR/generated
BASE="http://127.0.0.1:$PORT/?char=kk.adv.knight&clip=Walking_A&px=150"
# D22 windows are capped at 10 min (amended): --fast (4 s / 2 s), 3 steps (1/10/100; linear fit), and only the passes the
# series' question needs (passes column below). GATE_FULL=1 restores 8 s / 3 s, 4 steps, all passes.
if [ "${GATE_FULL:-0}" = 1 ]; then TIMING=(--duration 8 --warmup 3); STEPS=1,10,50,100; else TIMING=(--fast); STEPS=1,10,100; fi
COMMON=(--ready 'window.__avatr?.ready === true' --probe 'window.__avatr.probe()' --record 'window.__avatr.bench()'
        --visible-key visible --size 1920x1080 "${TIMING[@]}" --label mmo-avatr)

passes() { # cpu | gpu | gpu+state
  if [ "${GATE_FULL:-0}" = 1 ]; then echo "--gpu-pass --state-pass"; return; fi
  case "$1" in gpu) echo "--gpu-pass";; gpu+state) echo "--gpu-pass --state-pass";; *) echo "";; esac
}
near() { # name, passes, options, [URL suffix: lab-only flags such as &arrays=1]
  # shellcheck disable=SC2046
  node perf-trace.mjs --url "$BASE${4:-}" "${COMMON[@]}" $(passes "$2") \
    --setup "window.__avatr.setOptions($3).then(() => window.__avatr.setCount(\$v))" --series "$STEPS" \
    --out "$OUT/gate-m1-near-$1.json" > /dev/null
}
variety() { # name, passes, options (count fixed at 100, $v = distinct models)
  # shellcheck disable=SC2046
  node perf-trace.mjs --url "$BASE" "${COMMON[@]}" $(passes "$2") --visible-expect 100 \
    --setup "window.__avatr.setOptions(Object.assign($3, { models: \$v })).then(() => window.__avatr.setCount(100))" --series "$STEPS" \
    --out "$OUT/gate-m1-variety-$1.json" > /dev/null
}

declare -A SERIES=(
  [near-parts]="near parts gpu+state {merge:false,shadows:true,direct:false,freeze:false,inst:false,custom:false,models:0}"
  [near-merged]="near merged gpu+state {merge:true,shadows:true,direct:false,freeze:false,inst:false,custom:false,models:0}"
  [near-direct]="near direct gpu {merge:true,shadows:true,direct:true,freeze:false,inst:false,custom:false,models:0}"
  [near-freeze]="near freeze gpu+state {merge:true,shadows:true,direct:true,freeze:true,inst:false,custom:false,models:0}"
  [near-inst]="near inst gpu+state {merge:true,shadows:true,direct:false,freeze:false,inst:true,custom:false,models:0}"
  [variety-direct]="variety direct cpu {merge:true,shadows:true,direct:true,freeze:true,inst:false,custom:false}"
  [variety-inst]="variety inst cpu {merge:true,shadows:true,direct:false,freeze:false,inst:true,custom:false}"
  [variety-inst-custom]="variety inst-custom cpu {merge:true,shadows:true,direct:false,freeze:false,inst:true,custom:true}"
  [near-inst-lod1]="near inst-lod1 gpu {merge:true,shadows:true,direct:false,freeze:false,inst:true,custom:false,models:0,lod:1}"
  [near-inst-lod1-arrays]="near inst-lod1-arrays gpu {merge:true,shadows:true,direct:false,freeze:false,inst:true,custom:false,models:0,lod:1} &arrays=1&multidraw=0"
  [near-inst-lod1-multidraw]="near inst-lod1-multidraw gpu {merge:true,shadows:true,direct:false,freeze:false,inst:true,custom:false,models:0,lod:1} &arrays=1&multidraw=1"
  [near-inst-lod2]="near inst-lod2 gpu {merge:true,shadows:true,direct:false,freeze:false,inst:true,custom:false,models:0,lod:2}"
  [variety-inst-lod1]="variety inst-lod1 cpu {merge:true,shadows:true,direct:false,freeze:false,inst:true,custom:false,lod:1}"
  [variety-inst-lod2]="variety inst-lod2 cpu {merge:true,shadows:true,direct:false,freeze:false,inst:true,custom:false,lod:2}"
)
ORDER=(near-parts near-merged near-direct near-freeze near-inst variety-direct variety-inst variety-inst-custom near-inst-lod1 near-inst-lod2 variety-inst-lod1 variety-inst-lod2)
RUN=("$@")
[ ${#RUN[@]} -eq 0 ] && RUN=("${ORDER[@]}")
for s in "${RUN[@]}"; do
  read -r kind name ps opts suffix <<< "${SERIES[$s]}"
  echo "== $s ($ps)"
  "$kind" "$name" "$ps" "$opts" "${suffix:-}"
done
echo "gate-m1 done"
