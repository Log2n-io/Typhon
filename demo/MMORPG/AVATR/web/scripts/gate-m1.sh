#!/bin/bash
# AVATR M1 gate set (D17/D21/D22), run inside a perf window granted by mmo-main. One invocation per series; each series
# runs three passes (gating vsync on, --gpu-pass vsync off, --state-pass). Output: ../generated/gate-m1-*.json
# Needs: lab dev server on 5331, asset serve on 5300, tools/perf-trace installed.
set -u
cd "$(dirname "$0")/../../../tools/perf-trace"
OUT=../../AVATR/generated
BASE="http://127.0.0.1:5331/?char=kk.adv.knight&clip=Walking_A&px=150"
COMMON=(--ready 'window.__avatr?.ready === true' --probe 'window.__avatr.probe()' --record 'window.__avatr.bench()'
        --visible-key visible --size 1920x1080 --duration 8 --warmup 3 --gpu-pass --state-pass --label mmo-avatr)

near() { # name, options
  node perf-trace.mjs --url "$BASE" "${COMMON[@]}" \
    --setup "window.__avatr.setOptions($2).then(() => window.__avatr.setCount(\$v))" --series 1,10,50,100 \
    --out "$OUT/gate-m1-near-$1.json" > /dev/null
}
variety() { # name, options (count fixed at 100, $v = distinct models)
  node perf-trace.mjs --url "$BASE" "${COMMON[@]}" --visible-expect 100 \
    --setup "window.__avatr.setOptions(Object.assign($2, { models: \$v })).then(() => window.__avatr.setCount(100))" --series 1,10,50,100 \
    --out "$OUT/gate-m1-variety-$1.json" > /dev/null
}

near parts  "{merge:false,shadows:true,direct:false,freeze:false,inst:false,custom:false,models:0}"
near merged "{merge:true,shadows:true,direct:false,freeze:false,inst:false,custom:false,models:0}"
near direct "{merge:true,shadows:true,direct:true,freeze:false,inst:false,custom:false,models:0}"
near freeze "{merge:true,shadows:true,direct:true,freeze:true,inst:false,custom:false,models:0}"
near inst   "{merge:true,shadows:true,direct:false,freeze:false,inst:true,custom:false,models:0}"
variety direct      "{merge:true,shadows:true,direct:true,freeze:true,inst:false,custom:false}"
variety inst        "{merge:true,shadows:true,direct:false,freeze:false,inst:true,custom:false}"
variety inst-custom "{merge:true,shadows:true,direct:false,freeze:false,inst:true,custom:true}"
echo "gate-m1 done"
