#!/usr/bin/env python3
"""MMORPG dependency check (0MAIN README §5, rule R1). Fails if a project references a module outside its allowed set.

Module = first path segment under demo/MMORPG. Exceptions are listed per project name.
Run: python3 scripts/check-deps.py  (exit 1 on violation)."""
import pathlib, re, sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
ALLOWED = {
    "KERNL": set(), "CODEX": {"KERNL"}, "ASSET": {"KERNL"},
    "TERRA": {"KERNL", "CODEX", "ASSET"}, "DUNGN": {"KERNL", "CODEX", "ASSET"},
    "DYNTR": {"KERNL", "TERRA", "ASSET"},  # prototype over TERRA's public API (rnd-dynamic-terrain.md)
    "MOTOR": {"KERNL"}, "PATHS": {"KERNL", "MOTOR"},
    "NETWK": {"KERNL"}, "GATES": {"KERNL"}, "BOTRS": {"KERNL", "NETWK", "MINDS", "PATHS", "MOTOR", "CODEX"},
}
PROJECT_EXCEPTIONS = {"Mmorpg.Motor.Sources": {"TERRA", "ASSET", "DUNGN"}}  # adapter only (2026-11-07)
ECS_EXTRA = {"NETWK"}  # §5: `*.Ecs` adapters = their module + Typhon.Engine + NETWK
# SHARD may reference every module's .Ecs adapter, GATES, NETWK and bundle readers: checked loosely (no FORBIDDEN BOTRS).
FORBIDDEN_ANYWHERE = {"BOTRS": {"SHARD"}}

def module_of(path: pathlib.Path) -> str:
    return path.resolve().relative_to(ROOT).parts[0]

errors = []
for proj in ROOT.rglob("*.csproj"):
    if any(p in ("bin", "obj", "node_modules") for p in proj.parts):
        continue
    mod = module_of(proj)
    allowed = ALLOWED.get(mod)
    for ref in re.findall(r'ProjectReference\s+Include="([^"]+)"', proj.read_text(encoding="utf-8")):
        target = (proj.parent / ref.replace("\\", "/")).resolve()
        try:
            tmod = module_of(target)
        except ValueError:
            continue  # outside demo/MMORPG (Typhon engine projects): governed by the .Ecs/SHARD rule, not here
        if tmod == mod:
            continue
        if tmod in FORBIDDEN_ANYWHERE.get(mod, set()):
            errors.append(f"{proj.relative_to(ROOT)} -> {tmod}: forbidden")
        elif allowed is not None and tmod not in allowed | PROJECT_EXCEPTIONS.get(proj.stem, set()) | (ECS_EXTRA if proj.stem.endswith(".Ecs") else set()):
            errors.append(f"{proj.relative_to(ROOT)} -> {tmod}: not in {sorted(allowed)}")

print("\n".join(errors) if errors else "check-deps: OK")
sys.exit(1 if errors else 0)
