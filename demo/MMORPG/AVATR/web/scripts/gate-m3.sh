#!/bin/bash
# AVATR M3 crowd series (D17/D21/D22, 10-min windows): the tiered + VAT path toward the SWG baseline (2 048 + hero ≤ 4 ms).
# Orthographic bench at a fixed projected height, so every character sits in ONE tier: px 40 ≈ 54 m equivalent (far: VAT),
# px 150 ≈ 14 m (near: CPU mixer). Mixed curated models, all N in view (verified), walk-hit-4 scenario, 1920×1080.
# Production build (vite build + preview on 5339), like gate-m1.sh.
#
# Usage: bash scripts/gate-m3.sh [series ...]   series: profile far far-noshadow near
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
URL="http://127.0.0.1:$PORT/?char=kk.adv.knight&scenario=walk-hit-4&lodt=6&tiers="
COMMON=(--ready 'window.__avatr?.ready === true' --probe 'window.__avatr.probe()' --record 'window.__avatr.bench()'
        --visible-key visible --size 1920x1080 --fast --label mmo-avatr)

crowd() { # name, px, vat mode, shadows (true|false), steps, extra perf-trace flags
  # the URL carries every option the setup applies (inst, custom, models, shadows): --fresh-check then loads the same scene
  node perf-trace.mjs --url "$URL&px=$2&vat=$3&vathit=0&inst=1&custom=1&models=0&sh=$([ "$4" = true ] && echo 1 || echo 0)" "${COMMON[@]}" ${6:-} \
    --setup "window.__avatr.setOptions({inst:true,shadows:$4,custom:true,models:0}).then(() => window.__avatr.setCount(\$v))" \
    --series "$5" --out "$OUT/gate-m3-$1.json" > /dev/null
}

street() { # name, URL suffix (tier policy, shadow LOD), steps: the perspective street (gameplay camera, mixed tiers)
  node perf-trace.mjs --url "http://127.0.0.1:$PORT/?char=kk.adv.knight&scenario=walk-hit-4&lodt=6&tiers=&custom=1&inst=1&street=150$2"     --ready 'window.__avatr?.ready === true' --probe 'window.__avatr.probe()' --size 1920x1080 --fast --label mmo-avatr --gpu-pass --fresh-check n     --setup "window.__avatr.setOptions({inst:true,shadows:true,custom:true,models:0}).then(() => window.__avatr.setCount(\$v))"     --series "$3" --out "$OUT/gate-m3-$1.json" > /dev/null
}

declare -A SERIES=(
  [profile]="crowd profile 40 far true 2048 --cpu-profile"
  [heap]="crowd heap 40 far true 2048 --heap"
  [far2048]="crowd far2048 40 far true 2048 --gpu-pass --fresh-check n"
  [near-heap]="crowd near-heap 150 far true 100 --heap"
  [far]="crowd far 40 far true 1,100,500,1000,2048 --gpu-pass"
  [far-noshadow]="crowd far-noshadow 40 far false 1,100,500,1000,2048"
  [near]="crowd near 150 far true 1,10,50,100 --gpu-pass"
  [street-A]="street street-A &vat=mid&vathit=0 500,1000,2048"
  [street-C]="street street-C &vat=mid&vathit=1 500,1000,2048"
  [street-A-slod]="street street-A-slod &vat=mid&vathit=0&shadowd=40&pcf=low&charrecv=0 500,1000,2048"
  [street-C-slod]="street street-C-slod &vat=mid&vathit=1&shadowd=40&pcf=low&charrecv=0 500,1000,2048"
)
ORDER=(profile far far-noshadow near)
RUN=("$@")
[ ${#RUN[@]} -eq 0 ] && RUN=("${ORDER[@]}")
for s in "${RUN[@]}"; do
  echo "== $s"
  if [[ "${SERIES[$s]}" == street* ]]; then
    read -r kind name suffix steps <<< "${SERIES[$s]}"
    "$kind" "$name" "$suffix" "$steps"
  else
    read -r kind name px vat sh steps extra <<< "${SERIES[$s]}"
    "$kind" "$name" "$px" "$vat" "$sh" "$steps" "${extra:-}"
  fi
done
echo "gate-m3 done"
