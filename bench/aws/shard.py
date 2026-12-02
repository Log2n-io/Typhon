#!/usr/bin/env python3
"""
Engine-suite test sharder for the CI merge gate.

WHY: the suite carries shared mutable PROCESS-static state (ArchetypeRegistry,
profiler rings, epoch registry). Run fixtures in parallel inside ONE process and
they pollute each other -> non-deterministic failures (cascade-diamond, OOB). The
authors' defence is 116 `[NonParallelizable]` fixtures, which pins the single
process ~91% serial -> ~9 min wall with 16 workers mostly idle.

FIX (this tool): run K `dotnet test` PROCESSES in parallel, each at workers=1.
Separate processes cannot share statics (a hard guarantee, not a probability
cut); workers=1 == a clean serial dev run, the known-green config. A final SERIAL
"quiet pass" runs the `Category=Sensitive` tests alone (timing/alloc/IO-contention
assertions that flake under any parallel load). Net locally: ~9 min -> ~55 s,
flaky-red -> green. See claude/design/Infrastructure/ci-merge-gate.md.

GATED PASSES (see GATED_PASSES below): some tests need a telemetry flag that is
OFF for the suite, and `TelemetryConfig` reads its configuration once when
Typhon.Engine loads -- before the first test runs -- so no fixture can flip one.
Those tests used to be `[Explicit] [Category("Manual")]`, i.e. run nowhere, with
a comment saying the tier "would have to fork a differently-configured process".
This tool already forks eight; one more with different env vars costs seconds and
turns a fixture that ran nowhere into one the gate runs. Each pass names its
category and the environment it runs under; those categories are excluded from
the parallel shards, exactly as `Sensitive` is, so a gated test runs ONCE, under
the flags it needs.

Modes:
  run  --results-dir DIR        execute the committed shards.json (CI uses this)
  plan --k K --trx FILE...      regenerate shards.json from one or more trx — pass the
                                per-shard trx of a gate run to rebalance (maintenance)

`run` is correctness-robust: shard 0 is a CATCH-ALL (negative filter = everything
not explicitly assigned to shards 1..K-1), so a newly-added test class can never
silently escape the gate -- it lands in shard 0. shards.json therefore only needs
regenerating for BALANCE, never for coverage (same contract as the
test-affected map).

Env knobs (run mode): SHARD_REPO (repo root, default cwd), SHARD_CONFIG (default
Release), SHARD_CONCURRENCY (shards to run at once, default = all of them).

ANOTHER PROJECT: SHARD_PROJECT (a .csproj, relative to SHARD_REPO) with SHARD_PLAN
(its own plan) shards a different suite with the same machinery — the SWG demo's
does, `bench/aws/shards-swg.json`. Its suite has the same reason to want it: process-
static state (TatooineReplication's counters) rules out fixtures in parallel in one
process, and most of its time is paced ticks, so K processes overlap almost freely.
A quiet or gated pass whose category no source file of the project names is skipped
rather than started: such a pass selects nothing and costs a test-host start.

SHARD_CONCURRENCY=1 runs the SAME plan strictly sequentially. That is what the macOS
arm64 nightly uses: a 3-core hosted runner cannot take K=8 concurrent processes (the
gate's K is sized for 16 physical cores), but running a DIFFERENT, looser filter there
silently changed which tests were selected -- NUnit runs [Explicit] tests when it reads
the filter as naming them, and a 2-term category filter qualifies where the gate's
305-term one does not. Reusing the gate's plan keeps nightly and gate selection
identical by construction instead of by two mechanisms that have to agree.
"""
import argparse, json, os, re, shutil, subprocess, sys, time
import xml.etree.ElementTree as ET
from concurrent.futures import ThreadPoolExecutor

HERE        = os.path.dirname(os.path.abspath(__file__))
REPO        = os.environ.get("SHARD_REPO") or os.getcwd()
TESTPROJ    = os.path.join(REPO, os.environ.get("SHARD_PROJECT") or os.path.join("test", "Typhon.Engine.Tests", "Typhon.Engine.Tests.csproj"))
RUNSETTINGS = os.path.join(HERE, "workers1.runsettings")
SHARDS_JSON = os.environ.get("SHARD_PLAN") or os.path.join(HERE, "shards.json")
CFG         = os.environ.get("SHARD_CONFIG", "Release")
NS          = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"
SENSITIVE_FILTER = None                   # the final serial quiet pass; built below, once GATE_EXCLUDED exists

# ── filters ─────────────────────────────────────────────────────────────────
# Quarantine = known-red (excluded everywhere). Sensitive = contention-flaky
# (excluded from the parallel shards, run alone in the serial pass). Nightly and
# Manual are the two [Explicit] tiers (#703): Nightly runs in its own workflow,
# Manual runs nowhere in CI and says why in source. The trailing '.' after each
# class name disambiguates class-name prefixes (`~Foo.` never matches `FooBar.`).
#
# Nightly/Manual are excluded BY CATEGORY rather than left to [Explicit]. NUnit
# decides whether an [Explicit] test runs by whether the filter "names" it, and
# that is exactly the subtlety that bit the arm64 nightly (see the docstring): a
# 2-term category filter qualifies where the gate's 305-term one does not. An
# explicit category exclusion does not depend on that judgement call.
GATE_EXCLUDED = ("Quarantine", "Nightly", "Manual")

def _excluded(extra=()):
    return "&".join(f"(Category!={c})" for c in tuple(GATE_EXCLUDED) + tuple(extra))

# ── gated passes ────────────────────────────────────────────────────────────
# One extra `dotnet test` process per entry, run after the quiet pass, with the
# given environment ON TOP of the gate's. The point is tests whose subject is a
# telemetry flag: `TelemetryConfig` is a static-constructor read of configuration
# that happens before the first test, so a flag cannot be flipped from inside a
# run — the only way to cover such a test is a process started with the flag set.
#
# Rules for a category listed here:
#   * It is EXCLUDED from the parallel shards (SHARD_EXCLUDED_CATEGORIES), so its
#     tests run exactly once, under these flags, and never bare — where they would
#     fail for the reason the flag exists.
#   * Its tests must be [NonParallelizable] in spirit: a pass runs at workers=1.
#   * They must PASS under the env, obviously, and must not depend on any flag
#     being off — a second pass is the answer for that, not a conditional test.
#
# A pass whose category selects nothing is not an error: it prints 0 tests and the
# entry stays as the place the next such test goes.
GATED_PASSES = (
    # label, category, env additions, why
    ("T", "TelemetryGated", {"TYPHON__PROFILER__SPATIAL__ENABLED": "true",
                             "TYPHON__PROFILER__CONCURRENCY__ENABLED": "true",
                             "TYPHON__PROFILER__SUBSCRIPTIONS__ENABLED": "true",
                             "TYPHON__PROFILER__ECS__ENABLED": "true",
                             "TYPHON__PROFILER__CORRELATION__ENABLED": "true",
                             "TYPHON__PROFILER__PAGETRACE__ENABLED": "true"},
     "telemetry subtrees the suite leaves off: spatial trace records (kinds 65-67), push-replication operator "
     "records (kinds 68-69) and per-session records (kinds 71-73), concurrency tracing, ECS tracing (view registry register/deregister, #865), request correlation (#1517) "
     "and the page trace (I7, PageTraceTests)"),
    # The mirror image of the pass above, and it exists for the same reason read backwards. The suite's own
    # typhon.telemetry.json turns strict mode ON for every fixture, deliberately, so the converted user-facing guards
    # actively catch misuse. The consequence is that NO test runs the configuration the Release NuGet ships, where
    # CheckConfig.Enabled is a static readonly false and the JIT deletes every CheckConfig.Require. A guard whose
    # ungated failure mode is a crash rather than silence is therefore untestable in this suite -- which is how #897
    # lived: four spatial predicates NREd from engine internals on every default deployment, and the suite could not
    # see it because the suite is never a default deployment. Env vars win over the json, so one variable inverts it.
    ("C", "ChecksOffGated", {"TYPHON__CHECKS__ENABLED": "false"},
     "strict mode OFF -- the configuration the Release NuGet ships, which this suite's typhon.telemetry.json turns ON "
     "suite-wide, so a guard that must hold without strict mode is otherwise only ever tested with it on"),
    # Correlation without the profiler (#1729): the causal scope has a use of its own (an application's logs and audit), so it must work with the
    # profiler master off, which neither the T pass (master on) nor the suite's default (correlation off) ever runs.
    ("X", "CorrelationScopeGated", {"TYPHON__PROFILER__ENABLED": "false",
                                    "TYPHON__PROFILER__CORRELATION__ENABLED": "true"},
     "request correlation's causal scope with the profiler off (#1729): CausalScope and the InTick hand-off carry the id, the profiler's records stay off"),
)

# Categories that run in a pass of their own and must therefore not run in the shards.
SHARD_EXCLUDED_CATEGORIES = ("Sensitive",) + tuple(c for _, c, _, _ in GATED_PASSES)

def gated_filter(category):
    return f"(Category={category})&{_excluded()}"

def positive_filter(classes):
    cls = "|".join(f"FullyQualifiedName~{c}." for c in classes)
    return f"{_excluded(SHARD_EXCLUDED_CATEGORIES)}&({cls})"

def catchall_filter(assigned_elsewhere):
    neg = "&".join(f"(FullyQualifiedName!~{c}.)" for c in assigned_elsewhere)
    base = _excluded(SHARD_EXCLUDED_CATEGORIES)
    return f"{base}&{neg}" if neg else base

# The quiet pass runs Sensitive ALONE, but a Sensitive test that is also quarantined or tiered stays out — otherwise
# the one filter in the run that does not honour GATE_EXCLUDED becomes the way an excluded test sneaks back in.
SENSITIVE_FILTER = f"(Category=Sensitive)&{_excluded()}"


# ── plan (maintenance) ──────────────────────────────────────────────────────

def trx_universe(trx_path):
    """[(fqn, className)] + className->duration, from a trx. --list-tests only
    yields NUnit display names (method only); the trx carries the real className."""
    pairs, durs = [], {}
    root = ET.parse(trx_path).getroot()
    id2cls, id2name = {}, {}
    for ut in root.iter(NS + "UnitTest"):
        tid = ut.get("id")
        tm = ut.find(NS + "TestMethod")
        if tid and tm is not None:
            id2cls[tid], id2name[tid] = tm.get("className"), tm.get("name")
    from datetime import datetime
    def p(x): return datetime.fromisoformat(x.replace("Z", "+00:00"))
    for r in root.iter(NS + "UnitTestResult"):
        tid = r.get("testId")
        cls = id2cls.get(tid)
        if not cls:
            continue
        # A test the run listed but never executed — [Explicit], or a Nightly/Manual tier the filter excludes — must not put its class in the plan.
        # A NAMED class that runs nothing is exactly what cmd_run's PLAN INTEGRITY check refuses: a plan regenerated from per-shard trx named ten
        # such classes and failed its first run. Left out, a class like that falls to the catch-all, where it runs what it would have run anyway.
        if r.get("outcome") == "NotExecuted":
            continue
        pairs.append((cls + "." + (id2name.get(tid) or ""), cls))
        s, e = r.get("startTime"), r.get("endTime")
        if s and e:
            durs[cls] = durs.get(cls, 0.0) + (p(e) - p(s)).total_seconds()
    return pairs, durs

def trx_universe_multi(trx_paths):
    """Union the universe across several trx — e.g. the per-shard trx of one CI gate
    run — so the plan can be regenerated directly from a sharded run instead of a
    single whole-suite trx. Each test class lives in exactly one shard, so a class's
    duration is taken as the max across files (robust to an accidentally-passed retry
    trx, which would otherwise double-count it)."""
    pairs, durs, seen = [], {}, set()
    for tp in trx_paths:
        p, d = trx_universe(tp)
        for fqn, cls in p:
            if fqn not in seen:
                seen.add(fqn)
                pairs.append((fqn, cls))
        for c, v in d.items():
            durs[c] = max(durs.get(c, 0.0), v)
    return pairs, durs

def cmd_plan(k, trx_paths):
    pairs, weights = trx_universe_multi(trx_paths)
    classes = sorted({cls for _, cls in pairs})
    # greedy longest-processing-time-first bin-pack by class duration
    bins, load = [[] for _ in range(k)], [0.0] * k
    for c in sorted(classes, key=lambda c: -weights.get(c, 0.01)):
        i = load.index(min(load))
        bins[i].append(c)
        load[i] += weights.get(c, 0.01)
    # bin 0 = catch-all (negative complement of bins 1..k-1)
    elsewhere = [c for b in bins[1:] for c in b]
    filters = [catchall_filter(elsewhere)] + [positive_filter(b) for b in bins[1:]]

    # SIMULATE the exact substring rule VSTest applies -> every test maps to one shard
    def hits(fqn):
        h = [j for j in range(1, k) if any((c + ".") in fqn for c in bins[j])]
        if not any((c + ".") in fqn for c in elsewhere):   # catch-all (bin 0)
            h.append(0)
        return h
    bad = [(fqn, hits(fqn)) for fqn, _ in pairs if len(hits(fqn)) != 1]
    print(f"tests={len(pairs)} classes={len(classes)} k={k}")
    for i, b in enumerate(bins):
        tag = " (catch-all)" if i == 0 else ""
        print(f"  shard {i}: {len(b):3d} classes, est {load[i]:6.1f}s{tag}")
    if bad:
        print(f"\nPARTITION BROKEN: {len(bad)} tests matched !=1 shard (showing 5):")
        for fqn, h in bad[:5]:
            print(f"  {fqn} -> {h}")
        raise SystemExit(1)
    print(f"\nPARTITION OK: all {len(pairs)} tests matched by exactly one shard.")
    print(f"est wall (max shard) = {max(load):.1f}s  vs serial sum {sum(load):.1f}s")
    write_plan([{"filter": f, "classes": (bins[i] if i else ["<catch-all>"])} for i, f in enumerate(filters)])
    print(f"wrote {SHARDS_JSON}")

LF = chr(10)

def write_plan(shards):
    """The committed format — 2-space indent, LF, trailing newline — whatever the OS, so a sync or a re-plan diffs only what changed."""
    with open(SHARDS_JSON, "w", encoding="utf-8", newline=LF) as fh:
        json.dump(shards, fh, indent=2)
        fh.write(LF)

_INCLUDED = re.compile(r"FullyQualifiedName~([\w.]+)\.")
_EXCLUDED = re.compile(r"\(FullyQualifiedName!~([\w.]+)\.\)")

def plan_problems(shards):
    """
    Everything that makes a plan's filters disagree with its class lists (empty == consistent).

    WHY (#1046): a shard's `filter` is what runs, its `classes` list is what the plan says it runs, and shard 0's filter is
    the NEGATIVE complement of every other shard's list. `cmd_plan` writes all three together, but `shards.json` is also
    edited by hand (#1004 added six Subscriptions classes to shard 4's list and filter without excluding them from shard 0),
    and nothing checked the result: those six classes ran twice, concurrently, in two shard processes, and collided on one
    temp database. `shard_integrity` cannot see this — every named class did execute, just twice.
    """
    problems = []
    if not shards or shards[0].get("classes") != ["<catch-all>"]:
        return ["shard 0 is not the catch-all (its classes must be [\"<catch-all>\"])"]

    owner = {}
    for i, s in enumerate(shards[1:], 1):
        classes = s.get("classes", [])
        for c in classes:
            if c in owner:
                problems.append(f"{c} is listed in shard {owner[c]} and shard {i}")
            else:
                owner[c] = i
        base, _, _ = s.get("filter", "").partition("&(FullyQualifiedName~")
        runs = set(_INCLUDED.findall(s.get("filter", "")))
        if base != _excluded(SHARD_EXCLUDED_CATEGORIES):
            problems.append(f"shard {i}: its filter's category exclusion is not the gate's ({_excluded(SHARD_EXCLUDED_CATEGORIES)})")
        for c in sorted(runs - set(classes)):
            problems.append(f"shard {i}: its filter runs {c}, which its classes list does not name")
        for c in sorted(set(classes) - runs):
            problems.append(f"shard {i}: its classes list names {c}, which its filter does not run")

    catchall = shards[0].get("filter", "")
    if not catchall.startswith(_excluded(SHARD_EXCLUDED_CATEGORIES)):
        problems.append(f"shard 0: its filter's category exclusion is not the gate's ({_excluded(SHARD_EXCLUDED_CATEGORIES)})")
    excluded = set(_EXCLUDED.findall(catchall))
    for c in sorted(set(owner) - excluded):
        problems.append(f"shard 0 does not exclude {c} (listed in shard {owner[c]}), so it runs twice")
    for c in sorted(excluded - set(owner)):
        problems.append(f"shard 0 excludes {c}, which no other shard lists, so it runs nowhere")
    return problems

def cmd_sync():
    """Rewrites every shard's filter from its classes list, keeping the partition as it is. The way to hand-edit the plan:
    move a class between `classes` lists, then sync, instead of editing filters (#1046)."""
    shards = json.load(open(SHARDS_JSON))
    elsewhere = [c for s in shards[1:] for c in s["classes"]]
    shards[0]["filter"] = catchall_filter(elsewhere)
    for s in shards[1:]:
        s["filter"] = positive_filter(s["classes"])
    problems = plan_problems(shards)
    if problems:
        print("[shard] cannot sync — the classes lists themselves are inconsistent:")
        for p in problems:
            print(f"  {p}")
        return 1
    write_plan(shards)
    print(f"[shard] synced {len(shards)} filters from their classes lists -> {SHARDS_JSON}")
    return 0

# ── run (CI) ────────────────────────────────────────────────────────────────

def project_names_category(category):
    """Whether any source file of the project under test names a category, as a quoted literal.

    A pass for a category the project never names would select nothing: it is skipped instead of started. Erring towards
    running — any mention of the string counts, a comment included — so a pass is skipped only where it certainly selects
    nothing."""
    root = os.path.dirname(TESTPROJ)
    needle = f'"{category}"'
    for d, dirs, files in os.walk(root):
        dirs[:] = [x for x in dirs if x not in ("bin", "obj", "TestResults")]
        for f in files:
            if f.endswith(".cs"):
                with open(os.path.join(d, f), encoding="utf-8", errors="replace") as fh:
                    if needle in fh.read():
                        return True
    return False

def skipped_trx(results_dir, label):
    """The trx a skipped pass would have written, removed if an earlier run left one: a missing file reads as an empty run, a stale one
    would report that run's results as this one's."""
    path = os.path.join(results_dir, f"shard{label}.trx")
    for stale in (path, os.path.join(results_dir, f"shard{label}.log")):
        if os.path.exists(stale):
            os.remove(stale)
    return path


def settings_for(flt, results_dir, label):
    """The shard's runsettings: RUNSETTINGS plus `flt` as its TestCaseFilter. The filter travels in a file because a plan grows with the suite and a
    command line does not: Windows caps one at 32 767 characters and shard 0's negative filter passed 31 000 (#1453); Linux caps one argument at
    128 KiB. Written beside the shard's trx and log, so a failed shard's exact filter stays on disk."""
    root = ET.parse(RUNSETTINGS).getroot()
    run_config = root.find("RunConfiguration")
    if run_config is None:
        run_config = ET.SubElement(root, "RunConfiguration")
    ET.SubElement(run_config, "TestCaseFilter").text = flt
    os.makedirs(results_dir, exist_ok=True)
    path = os.path.abspath(os.path.join(results_dir, f"shard{label}.runsettings"))
    ET.ElementTree(root).write(path, encoding="utf-8", xml_declaration=True)
    return path


def run_one(label, flt, results_dir, project=None, env_extra=None):
    trx = f"shard{label}.trx"
    cmd = ["dotnet", "test", project or TESTPROJ, "-c", CFG, "--no-build",
           "--settings", settings_for(flt, results_dir, label),
           "--logger", f"trx;LogFileName={trx}", "--results-directory", results_dir]
    # Inherited-plus-extra rather than a replacement: a bare env loses PATH, DOTNET_ROOT and the runner's own variables.
    env = None
    if env_extra:
        env = dict(os.environ)
        env.update(env_extra)
    t0 = time.time()
    r = subprocess.run(cmd, capture_output=True, text=True, env=env)
    with open(os.path.join(results_dir, f"shard{label}.log"), "w",
              encoding="utf-8", errors="replace") as fh:
        fh.write(r.stdout + "\n" + r.stderr)
    return label, r.returncode, time.time() - t0, os.path.join(results_dir, trx)

def parse_trx(path):
    if not os.path.exists(path):
        return (0, 0, 0)
    c = ET.parse(path).getroot().find(NS + "ResultSummary/" + NS + "Counters")
    return (0, 0, 0) if c is None else (int(c.get("total", 0)),
                                        int(c.get("passed", 0)), int(c.get("failed", 0)))

def all_results(path):
    """(className, name) -> outcome ('Passed'/'Failed'/...) for every test in a trx."""
    if not os.path.exists(path):
        return {}
    root = ET.parse(path).getroot()
    id2 = {}
    for ut in root.iter(NS + "UnitTest"):
        tid = ut.get("id")
        tm = ut.find(NS + "TestMethod")
        if tid and tm is not None:
            id2[tid] = (tm.get("className"), tm.get("name"))
    out = {}
    for r in root.iter(NS + "UnitTestResult"):
        key = id2.get(r.get("testId"))
        if key:
            out[key] = r.get("outcome")
    return out

def shard_integrity(shards, trx_paths):
    """
    Every class the PLAN names must have produced at least one executed test.

    WHY (#703): `cmd_plan` already refuses to write a plan whose classes do not partition the suite ("PARTITION
    BROKEN"), but nothing checked the other end — that the plan, when RUN, actually ran what it claimed. It did not:
    `shards.json` named `ChaosStressTests` and `Runtime.CheckerboardTests`, both class-level `[Ignore]`d, so two
    shards budgeted a slot, executed zero tests, and the gate reported green. `[Ignore]` is unconditional in NUnit —
    `--filter` cannot override it — so this is invisible from the filter alone and only the RESULTS can show it.

    Returns the sorted list of named-but-unexecuted classes (empty == healthy).
    """
    executed = set()
    for trx in trx_paths:
        for cls, _ in all_results(trx):
            executed.add(cls)

    missing = []
    for s in shards:
        for named in s.get("classes", []):
            if named.startswith("<"):          # shard 0's "<catch-all>" placeholder, not a class
                continue
            # trx classNames are fully qualified; a plan entry may be a suffix of one (`Runtime.CheckerboardTests`).
            if not any(e == named or e.endswith("." + named) for e in executed):
                missing.append(named)
    return sorted(set(missing))


# What vstest prints when the test host dies part-way. The trx then holds only the tests that finished, and the test that killed the host is not among them.
HOST_DIED_MARKERS = ("The active test run was aborted", "Test host process crashed", "Test Run Aborted")

def log_says_host_died(path):
    """Whether a `dotnet test` log says its test host died."""
    if not os.path.exists(path):
        return False
    with open(path, encoding="utf-8", errors="replace") as fh:
        text = fh.read()
    return any(marker in text for marker in HOST_DIED_MARKERS)

def host_died(results_dir, label):
    """Whether pass `label`'s test host died: a run that stopped part-way, whatever its trx says. The verdict read the trx alone, so a native crash in shard 0
    left ~171 tests unrun and the gate reported PASS (#1391)."""
    return log_says_host_died(os.path.join(results_dir, f"shard{label}.log"))

def keep_crash_log(results_dir, label):
    """The dead host's log, under a name the re-run does not overwrite: its stack is the only record of a crash that does not come back."""
    path = os.path.join(results_dir, f"shard{label}.log")
    shutil.copyfile(path, os.path.join(results_dir, f"shard{label}.crash.log"))
    print(f"\nshard {label}: the test host DIED part-way (shard{label}.crash.log) — running it once more...", flush=True)

def run_surviving(label, flt, results_dir, crashed, env_extra=None):
    """`run_one` for a pass with no retry of its own: once more if its host died, its label added to `crashed`."""
    result = run_one(label, flt, results_dir, env_extra=env_extra)
    if host_died(results_dir, label):
        keep_crash_log(results_dir, label)
        crashed.add(label)
        result = run_one(label, flt, results_dir, env_extra=env_extra)
    return result

def cmd_run(results_dir):
    shards = json.load(open(SHARDS_JSON))
    # Before spending a minute of shards on it: a plan whose filters disagree with its lists runs some classes twice or not
    # at all, and neither shows up as a failure (#1046).
    problems = plan_problems(shards)
    if problems:
        print(f"[shard] PLAN INCONSISTENT (BLOCKING) — {len(problems)} problem(s) in {SHARDS_JSON}; fix the classes lists, then "
              "`python3 bench/aws/shard.py sync`:", flush=True)
        for p in problems:
            print(f"  {p}", flush=True)
        return 1
    os.makedirs(results_dir, exist_ok=True)
    # Default = every shard at once (the gate). SHARD_CONCURRENCY caps it without touching the PLAN, so a
    # core-poor runner slows down instead of silently testing a different set.
    conc = max(1, int(os.environ.get("SHARD_CONCURRENCY") or len(shards)))
    gated = ", ".join(f"{label}={category}" for label, category, _, _ in GATED_PASSES)
    print(f"[shard] {len(shards)} shards (workers=1, {conc} at a time) + serial Sensitive pass"
          f"{f' + gated passes ({gated})' if gated else ''}; cfg={CFG} repo={REPO}", flush=True)
    t0 = time.time()
    results = []
    with ThreadPoolExecutor(max_workers=conc) as ex:
        futs = [ex.submit(run_one, str(i), s["filter"], results_dir)
                for i, s in enumerate(shards)]
        for f in futs:
            results.append(f.result())

    # Infrastructure retry, once per shard. A shard whose run produced NO results tested nothing, and its outcome says nothing about the code: seen
    # locally on 2026-09-12, every shard AND the quiet pass aborted with "vstest.console process failed to connect to testhost process after 90
    # seconds" while the box was busy, and an identical rerun minutes later was green in 47 s. Without this the plan-integrity check (correctly) fails
    # the run on dozens of "classes that ran zero tests", and the only remedy is to rerun everything. A shard that is genuinely broken aborts again.
    # A host that died part-way gets the same one retry, for a different reason: what it left is a partial trx, and the tests it never reached say nothing.
    # Dead again, the verdict below is FAIL (#1391).
    crashed = set()
    for label, _, _, trx in [r for r in results if parse_trx(r[3])[0] == 0 or host_died(results_dir, r[0])]:
        if host_died(results_dir, label):
            keep_crash_log(results_dir, label)
            crashed.add(label)
        else:
            print(f"\nshard {label} produced no results (testhost never connected) — running it once more...", flush=True)
        results = [r for r in results if r[0] != label] + [run_one(label, shards[int(label)]["filter"], results_dir)]
    par = time.time() - t0
    results.sort(key=lambda x: int(x[0]))
    tot = pas = fail = 0
    print("\nshard   rc   time   total  passed  failed", flush=True)
    for label, rc, dt, trx in results:
        t, p, f = parse_trx(trx); tot += t; pas += p; fail += f
        print(f"  {label:>2}  {rc:3d}  {dt:5.0f}s  {t:5d}  {p:5d}  {f:5d}", flush=True)

    # Each pass's last exit code and failed-test count: a run that exited non-zero with no failure recorded did not finish, whatever its log says.
    final_rcs = {}
    for label, rc, _, trx in results:
        final_rcs[label] = (rc, parse_trx(trx)[2])

    s0 = time.time()
    if project_names_category("Sensitive"):
        print("\nserial quiet pass (Category=Sensitive, workers=1, no siblings)...", flush=True)
        _, src, sdt, strx = run_surviving("S", SENSITIVE_FILTER, results_dir, crashed)
        st, sp, sf = parse_trx(strx); tot += st; pas += sp; fail += sf
        print(f"   S  {src:3d}  {sdt:5.0f}s  {st:5d}  {sp:5d}  {sf:5d}", flush=True)
        final_rcs["S"] = (src, sf)
    else:
        strx = skipped_trx(results_dir, "S")
        print("\nserial quiet pass skipped: no test of this project is Category=Sensitive", flush=True)
    ser = time.time() - s0

    # ── gated passes ────────────────────────────────────────────────────────
    # One process per entry, with its flags set. A pass that selects no test prints zeros and costs ~2 s; that is the
    # price of the entry staying in the table as the place the next flag-dependent test goes.
    gated_trx = []
    gated_secs = 0.0
    for label, category, env_extra, why in GATED_PASSES:
        if not project_names_category(category):
            print(f"\ngated pass {label} skipped: no test of this project is Category={category}", flush=True)
            gated_trx.append(skipped_trx(results_dir, label))
            continue
        print(f"\ngated pass {label} (Category={category}, workers=1) — {why}...", flush=True)
        g0 = time.time()
        _, grc, gdt, gtrx = run_surviving(label, gated_filter(category), results_dir, crashed, env_extra=env_extra)
        gated_secs += time.time() - g0
        gt, gp, gf = parse_trx(gtrx); tot += gt; pas += gp; fail += gf
        gated_trx.append(gtrx)
        print(f"   {label}  {grc:3d}  {gdt:5.0f}s  {gt:5d}  {gp:5d}  {gf:5d}", flush=True)
        final_rcs[label] = (grc, gf)

    # ── Retry pass ───────────────────────────────────────────────────────────
    # The suite carries a long tail of low-probability TIMING flakes: concurrency/
    # scheduler/leak tests that assert async completion within a window too tight on
    # slow CI cores (they pass ~100% on a fast box). Quarantining them one-by-one is
    # chasing a distribution, not a bug list. Instead, re-run the failures ALONE: a
    # ~5% flake clears at 0.05^2 ≈ 0.3% after one retry. A REAL regression fails every
    # attempt (an engine race would also flake on the fast box — these don't), so retry
    # absorbs test-window fragility WITHOUT masking real bugs. Flaked-but-recovered
    # tests are listed (transparency), not hidden.
    initial_fail = fail
    # Failures are bucketed by the ENVIRONMENT they must be retried under. A gated test re-run without its flag fails
    # again for a reason that has nothing to do with the code — it would be reported as "still failing after 2 retries,
    # likely a real regression", which is exactly the wrong conclusion. Bucket key: None for the gate's own environment,
    # otherwise the pass label.
    failed_by_env = {None: set()}
    for trx in [t for _, _, _, t in results] + [strx]:
        failed_by_env[None] |= {k for k, o in all_results(trx).items() if o == "Failed"}
    for (label, _, _, _), trx in zip(GATED_PASSES, gated_trx):
        gated_failures = {k for k, o in all_results(trx).items() if o == "Failed"}
        if gated_failures:
            failed_by_env[label] = gated_failures

    gated_env = {label: env for label, _, env, _ in GATED_PASSES}
    flaked = set()
    retry_secs = 0.0
    MAX_RETRIES = 2
    for attempt in range(1, MAX_RETRIES + 1):
        if not any(failed_by_env.values()):
            break
        for env_label in sorted(failed_by_env, key=lambda x: (x is not None, x)):
            bucket = failed_by_env[env_label]
            if not bucket:
                continue
            classes = sorted({c for c, _ in bucket})
            rflt = _excluded() + "&(" + "|".join(f"FullyQualifiedName~{c}." for c in classes) + ")"
            where = "" if env_label is None else f" under gated pass {env_label}'s environment"
            print(f"\nretry {attempt}/{MAX_RETRIES}: re-running {len(bucket)} failed test(s) "
                  f"in {len(classes)} class(es), alone (workers=1){where}...", flush=True)
            suffix = f"R{attempt}" if env_label is None else f"R{attempt}{env_label}"
            _, _, rdt, rtrx = run_one(suffix, rflt, results_dir, env_extra=gated_env.get(env_label))
            retry_secs += rdt
            res = all_results(rtrx)

            # A retry that produced NO results tested nothing, and its outcome says nothing about the code — the same reasoning the
            # shards get above, applied where it was missing. Seen on 2026-09-27: a retry died with "Test host process crashed", wrote
            # no trx, and was therefore counted as "recovered 0, still failing 1" — which the verdict then reported as "likely a real
            # regression" about a test that passed on the next attempt and 3/3 in isolation. An attempt that did not run must not
            # consume one of the two, or a host crash becomes a red gate. Nor may an attempt whose host died part-way: the retry runs whole classes, so what it
            # reported as recovered says nothing of the siblings it never reached (#1391). Its failures stay, for the next attempt to run.
            if host_died(results_dir, suffix):
                keep_crash_log(results_dir, suffix)
                crashed.add(suffix)
            if not res or host_died(results_dir, suffix):
                print(f"   {suffix}  {rdt:5.0f}s  produced NO results (testhost never connected, or the host died) — not counted "
                      "as an attempt", flush=True)
                continue

            recovered = {t for t in bucket if res.get(t) == "Passed"}
            flaked |= recovered
            failed_by_env[env_label] = bucket - recovered
            print(f"   {suffix}  {rdt:5.0f}s  recovered {len(recovered)}, still failing "
                  f"{len(failed_by_env[env_label])}", flush=True)

    failed = set().union(*failed_by_env.values()) if failed_by_env else set()

    # ── Plan integrity ───────────────────────────────────────────────────────
    # Checked AFTER the retries so it sees every trx the run produced, and folded into the verdict: a plan that
    # names a class it never runs is a false green, which is exactly as blocking as a failing test.
    unexecuted = shard_integrity(shards, [t for _, _, _, t in results] + [strx])

    # The last run of every pass, by its log or by an exit code no failed test explains. A retry's own crash is not here: the tests it did not reach are still in
    # `failed`. Shard 0's catch-all names no class, so the plan-integrity check cannot see it finish nothing.
    labels = [r[0] for r in results] + ["S"] + [label for label, _, _, _ in GATED_PASSES]
    aborted = [label for label in labels if host_died(results_dir, label) or (final_rcs.get(label, (0, 0))[0] != 0 and final_rcs[label][1] == 0)]

    overall = 0 if not failed and not unexecuted and not aborted else 1
    print(f"\n[shard] WALL={par + ser + retry_secs:.0f}s "
          f"(parallel {par:.0f}s + serial {ser:.0f}s + retry {retry_secs:.0f}s)  "
          f"total={tot} initial-failed={initial_fail}", flush=True)
    if flaked:
        print(f"[shard] FLAKED — failed then passed on retry (low-prob timing flakes, investigate, NON-blocking):", flush=True)
        for c, n in sorted(flaked):
            print(f"          ~ {c}.{n}", flush=True)
    if failed:
        print(f"[shard] STILL FAILING after {MAX_RETRIES} retries (BLOCKING — likely a real regression):", flush=True)
        for c, n in sorted(failed):
            print(f"          x {c}.{n}", flush=True)
    recovered_crashes = sorted(crashed - set(aborted))
    if recovered_crashes:
        print("[shard] HOST CRASHED, clean on its re-run (a native crash is never a timing flake: investigate, NON-blocking) — "
              f"see shard<label>.crash.log: {', '.join(recovered_crashes)}", flush=True)
    if aborted:
        print(f"[shard] HOST DIED (BLOCKING) — the test host of pass(es) {', '.join(aborted)} died on its last run: the tests it never reached did not "
              "pass, whatever the totals above say.", flush=True)
    if unexecuted:
        print(f"[shard] PLAN INTEGRITY (BLOCKING) — {len(unexecuted)} class(es) named by shards.json ran ZERO tests. "
              f"The gate budgeted a slot for each and reported on nothing:", flush=True)
        for c in unexecuted:
            print(f"          0 {c}", flush=True)
        print("[shard]   Fix: un-suppress the fixture, or drop the class from shards.json if it now belongs to an "
              "excluded tier (Quarantine/Nightly/Manual). A named class that runs nothing is a false green.",
              flush=True)
    tail = f" ({len(flaked)} flaked, recovered)" if flaked and not overall else ""
    print(f"[shard] OVERALL={'PASS' if overall == 0 else 'FAIL'}{tail}", flush=True)
    return overall

# ── retry (any project) ─────────────────────────────────────────────────────

def cmd_retry(trx_path, project, results_dir, label, log_path=None):
    """Re-run the failures recorded in `trx_path`, alone, under the same policy `cmd_run` applies to the shards.

    The engine suite got this net when it was sharded (#405); the Workbench suite never did, because `run-gate.sh`
    invokes it with a bare `dotnet test`. That asymmetry means an identical-probability timing flake is absorbed in
    one project and hard-red in the other — a property of which directory a file sits in, not of the test. This is
    the same policy, same trx parsing and same MAX_RETRIES, applied through the same `run_one`.

    It deliberately does NOT weaken the verdict: a test that fails every attempt still returns non-zero. `#774` is
    the worked example — reliably red, so no number of retries may turn it green, and quarantine is the only honest
    way to take it off the gate.
    """
    # A host that died part-way recorded a failure or two and never reached the rest: re-running what it recorded would turn that into a pass (#1391).
    if log_path and log_says_host_died(log_path):
        print(f"[retry] {os.path.basename(log_path)} says the test host DIED: the tests it never reached did not pass — verdict unchanged.", flush=True)
        return 1

    failed = {k for k, o in all_results(trx_path).items() if o == "Failed"}
    if not failed:
        # A non-zero exit with no recorded failure is a real failure of a different kind: a crashed host, a build
        # error, a zero-test run. Absorbing it here would be exactly the false green this file's plan-integrity
        # check exists to prevent.
        print(f"[retry] {os.path.basename(trx_path)} records no failed test — nothing to retry, verdict unchanged.",
              flush=True)
        return 1

    flaked = set()
    for attempt in range(1, MAX_RETRIES + 1):
        if not failed:
            break
        classes = sorted({c for c, _ in failed})
        rflt = _excluded() + "&(" + "|".join(f"FullyQualifiedName~{c}." for c in classes) + ")"
        print(f"\n[retry] {attempt}/{MAX_RETRIES}: re-running {len(failed)} failed test(s) in {len(classes)} "
              f"class(es), alone (workers=1)...", flush=True)
        _, _, rdt, rtrx = run_one(f"{label}R{attempt}", rflt, results_dir, project=project)
        if host_died(results_dir, f"{label}R{attempt}"):
            print(f"[retry]   R{attempt}  {rdt:5.0f}s  the test host DIED — not counted as an attempt", flush=True)
            continue

        res = all_results(rtrx)
        recovered = {t for t in failed if res.get(t) == "Passed"}
        flaked |= recovered
        failed -= recovered
        print(f"[retry]   R{attempt}  {rdt:5.0f}s  recovered {len(recovered)}, still failing {len(failed)}", flush=True)

    if flaked:
        print("[retry] FLAKED — failed then passed on retry (low-prob timing flakes, investigate, NON-blocking):",
              flush=True)
        for c, n in sorted(flaked):
            print(f"          ~ {c}.{n}", flush=True)
    if failed:
        print(f"[retry] STILL FAILING after {MAX_RETRIES} retries (BLOCKING — likely a real regression):", flush=True)
        for c, n in sorted(failed):
            print(f"          x {c}.{n}", flush=True)
    return 0 if not failed else 1

# ── main ────────────────────────────────────────────────────────────────────

if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest="cmd", required=True)
    pr = sub.add_parser("run");  pr.add_argument("--results-dir", required=True)
    pp = sub.add_parser("plan"); pp.add_argument("--k", type=int, default=8)
    pp.add_argument("--trx", required=True, nargs="+")
    pt = sub.add_parser("retry"); pt.add_argument("--trx", required=True)
    pt.add_argument("--project", required=True)
    pt.add_argument("--results-dir", required=True)
    pt.add_argument("--label", default="W")
    pt.add_argument("--log", help="the failed run's dotnet test log: a host that died there is not retried")

    # Print the gate's category exclusion so a suite that is NOT sharded can apply the same one. The Workbench suite is
    # a bare `dotnet test`, and it honoured no exclusion at all until #774 — which is precisely the hole the comment on
    # SENSITIVE_FILTER warns about: the one filter in the run that ignores GATE_EXCLUDED is how an excluded test gets
    # back in. Exposing the string keeps ONE definition rather than a second copy that drifts.
    sub.add_parser("filter")
    sub.add_parser("sync")    # rewrite every filter from its classes list (the way to hand-edit the plan)
    sub.add_parser("check")   # the plan-consistency check alone, as cmd_run applies it

    a = ap.parse_args()
    if a.cmd == "filter":
        print(_excluded())
    elif a.cmd == "sync":
        sys.exit(cmd_sync())
    elif a.cmd == "check":
        problems = plan_problems(json.load(open(SHARDS_JSON)))
        for p in problems:
            print(p)
        print(f"[shard] plan {'INCONSISTENT' if problems else 'consistent'}: {SHARDS_JSON}")
        sys.exit(1 if problems else 0)
    elif a.cmd == "plan":
        cmd_plan(a.k, a.trx)
    elif a.cmd == "retry":
        sys.exit(cmd_retry(a.trx, a.project, a.results_dir, a.label, a.log))
    else:
        sys.exit(cmd_run(a.results_dir))
