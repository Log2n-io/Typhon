import { useTelemetrySession } from '@/hooks/profiler/useTelemetrySession';
import { useEffect, useRef, useState } from 'react';
import { ChevronRight, Link2, Unlink2 } from 'lucide-react';
import { useSessionStore, useSessionCapability } from '@/stores/useSessionStore';
import { useHeartbeat } from '@/hooks/streams/useHeartbeat';
import { useProfilerViewStore } from '@/stores/useProfilerViewStore';
import RealmScopeChip from './components/RealmScopeChip';
import RuntimeTransport from './components/RuntimeTransport';
import { useRuntimeControlStream } from '@/hooks/runtime/useRuntimeControlStream';
import { useRuntimeControlStore } from '@/stores/useRuntimeControlStore';
import { useSelectionStore } from '@/stores/useSelectionStore';
import { resolveChain, selectionRefLabel, type SelectionRef } from '@/stores/selectionChain';
import { useEnvTagStore, ENV_TAG_STYLE, type EnvTag } from '@/stores/useEnvTagStore';
import { useComponentNames } from '@/hooks/queryConsole/useComponentNames';
import { useArchetypeNames } from '@/hooks/queryConsole/useArchetypeNames';
import { useProfileList, type Profile } from '@/hooks/profiles/useProfileList';

const ENV_OPTIONS: EnvTag[] = ['none', 'dev', 'staging', 'prod'];
const KIND_LABEL: Record<string, string> = { open: 'Open', trace: 'Trace', attach: 'Attach', none: '—' };

/** Compact µs→ms readout for the trace/attach time-window scope. */
function fmtMs(us: number): string {
  return `${(us / 1000).toFixed(1)}ms`;
}

const compactNum = new Intl.NumberFormat(undefined, { notation: 'compact', maximumFractionDigits: 1 });

/**
 * How far the database has moved since the attached capture closed (#618 §4.6). Measured in transactions, which is
 * exact, rather than inferred from timestamps. Mirrors the Profiles panel's wording so the same fact reads the same
 * way in both places — and reuses the panel's server-computed figure rather than recomputing it here.
 */
function driftLabel(profile: Profile): string {
  if (!profile.belongsToDatabase || profile.driftTransactions === null) return 'drift unknown';
  if (profile.driftTransactions === 0) return 'current';
  return `${compactNum.format(profile.driftTransactions)} txns behind`;
}

/**
 * Global Context Bar (zone B) — the always-on "where am I" strip beneath the menu bar (context-bar.md):
 * session **identity** + environment tag, the global **scope** (revision for Open, time window for
 * Trace/Attach), and a **breadcrumb** mirroring the Inspector containment chain off the unified bus.
 * Each crumb navigates the bus up the chain. New in Stage 1 (#373), zone B.
 */
export default function ContextBar() {
  const kind = useSessionStore((s) => s.kind);
  const filePath = useSessionStore((s) => s.filePath);
  const { status } = useHeartbeat();
  const viewRange = useProfilerViewStore((s) => s.viewRange);
  const scopeLinked = useProfilerViewStore((s) => s.scopeLinked);
  const setScopeLinked = useProfilerViewStore((s) => s.setScopeLinked);
  const leaf = useSelectionStore((s) => s.leaf);
  const select = useSelectionStore((s) => s.select);
  const envTag = useEnvTagStore((s) => s.get(filePath));
  const setEnvTag = useEnvTagStore((s) => s.set);
  // Friendly crumb labels: a component shows its smart short name, an archetype its name (or `#id` if unnamed) —
  // matching the Schema Explorer / Inspector. Falls back to the raw ref before the session name maps load.
  const { label: componentLabel } = useComponentNames();
  const { label: archLabel } = useArchetypeNames();
  const refLabel = (c: SelectionRef): string =>
    selectionRefLabel(c, { component: componentLabel, archetype: (id) => archLabel(`#${id}`) });

  const connected = kind !== 'none';
  const fileLabel = filePath ? (filePath.split(/[\\/]/).pop() ?? filePath) : kind;
  const isProfiler = useSessionCapability('profiler');
  const hasDatabase = useSessionCapability('database');
  const hasRealms = useSessionCapability('realms');
  // Telemetry populates the realm scope picker on a session with no readable catalog — an attach — which is exactly
  // where the two panels it scopes live.
  const { hasTelemetry } = useTelemetrySession();
  // Runtime control (ADR-078): the engine's echoed state, for the transport below. Mounted here because the bar is always on screen.
  useRuntimeControlStream();
  const controlKnown = useRuntimeControlStore((s) => s.state !== null);

  // The drift readout. Only an open database with a capture attached has both coordinates to compare — a standalone
  // trace has no database to be behind, and a bare database has no capture. The hook no-ops without a database.
  const { profiles, databaseTsn } = useProfileList();
  const activeProfileId = useSessionStore((s) => s.activeProfileId);
  const activeProfile = activeProfileId ? (profiles.find((p) => p.profileId === activeProfileId) ?? null) : null;
  const dotColor = connected && status === 'green' ? 'bg-green-500' : 'bg-muted-foreground';

  // Breadcrumb = containment ancestors (root → parent) then the leaf itself, all clickable.
  const crumbs: SelectionRef[] = leaf
    ? [...resolveChain(leaf, useSelectionStore.getState()), { type: leaf.type, ref: leaf.ref }]
    : [];

  const tone = ENV_TAG_STYLE[envTag];

  return (
    <div
      className={
        'flex h-[26px] shrink-0 items-center gap-2 border-b border-border bg-card px-3 ' +
        'text-fs-base text-muted-foreground ' +
        tone.barTint
      }
    >
      {/* Identity */}
      <span className={`h-2 w-2 shrink-0 rounded-full ${dotColor}`} aria-hidden="true" />
      <span className="max-w-[28ch] truncate font-medium text-foreground" title={filePath ?? undefined}>
        {fileLabel}
      </span>

      {/* Environment tag */}
      <EnvTagPicker value={envTag} disabled={!filePath} onChange={(t) => filePath && setEnvTag(filePath, t)} />

      <span aria-hidden="true">·</span>
      <span>{KIND_LABEL[kind] ?? kind}</span>

      {/* Scope — the database's coordinate. Shown whenever there IS a database, including one with a capture attached:
          §5.7's first rule is never to present trace-time and now-time as the same instant, and the way to honour that
          is to show BOTH, not to let one replace the other. Before #618 attaching a capture swapped the revision out
          for the trace window, which quietly dropped the database's own coordinate off the bar. */}
      {hasDatabase && (
        <>
          <span aria-hidden="true">·</span>
          <span title="Database read revision (HEAD until a revision counter exists)">@HEAD</span>
        </>
      )}

      {/* Scope — which world. The third global scope (IA §3.4), beside the revision because both answer "where in this
          database am I": the revision is when, the realm is where. Shown only when the session HAS realms, so a
          single-world database's bar is byte-for-byte what it was.

          It used to require a DATABASE too, because the picker was populated from the realm catalog — read out of the
          file — so on a live attach it would have been an empty control narrowing nothing, the dead affordance IA §7
          rules out. That is no longer true: the picker now lists realms from the per-realm RATE records as well, which
          an attach session carries and a plain file does not, and the two telemetry panels it scopes are attach-first.
          So the gate is a database OR telemetry — either source populates it, and with neither it is still hidden. */}
      {hasRealms && (hasDatabase || hasTelemetry) && (
        <>
          <span aria-hidden="true">·</span>
          <RealmScopeChip />
        </>
      )}

      {/* Drift between the two coordinates — the readout §4.6 calls "frequently the answer someone debugging a
          regression is looking for". Server-computed, from the same figure the Profiles panel shows. */}
      {activeProfile && (
        <>
          <span aria-hidden="true">·</span>
          <span
            className={
              driftLabel(activeProfile) === 'current' ? 'text-muted-foreground' : 'text-amber-600 dark:text-amber-400'
            }
            title={
              `This profile closed at transaction ${activeProfile.tsnMax}; the database is at ${databaseTsn}. ` +
              'Everything the profile shows is from that earlier state.'
            }
            data-testid="context-drift"
          >
            {driftLabel(activeProfile)}
          </span>
        </>
      )}

      {/* Scope — the capture's coordinate. Sits alongside the database's rather than replacing it. */}
      {isProfiler && (
        <span className="flex items-center gap-1.5">
          <span aria-hidden="true">·</span>
          {viewRange.endUs > viewRange.startUs ? (
            <span className="tabular-nums" title="Time window (global scope)">
              ⟮ {fmtMs(viewRange.startUs)}–{fmtMs(viewRange.endUs)} ⟯
            </span>
          ) : (
            <span title="Full trace (no window selected)">full trace</span>
          )}
          {/* Linked/unlink toggle (GAP-11, stage-3 Phase 3): linked = the scheduling cluster follows this window;
              unlinked freezes them so the timeline can move without disturbing the panels under study. */}
          <button
            type="button"
            onClick={() => setScopeLinked(!scopeLinked)}
            aria-pressed={scopeLinked}
            aria-label={scopeLinked ? 'Scope linked — click to unlink' : 'Scope unlinked — click to re-link'}
            title={
              scopeLinked
                ? 'Scope linked — the scheduling panels (System DAG / Critical Path / Data Flow) follow this window. ' +
                  'Click to unlink and freeze them at the current window.'
                : 'Scope unlinked — the scheduling panels are frozen; move the timeline freely without disturbing them. ' +
                  'Click to re-link.'
            }
            className={
              'flex h-5 w-5 shrink-0 items-center justify-center rounded hover:bg-muted/60 ' +
              (scopeLinked ? 'text-muted-foreground hover:text-foreground' : 'text-amber-500')
            }
          >
            {scopeLinked ? <Link2 className="h-3.5 w-3.5" /> : <Unlink2 className="h-3.5 w-3.5" />}
          </button>
        </span>
      )}

      {/* Runtime transport — pause / step / speed of the live engine, beside the capture's coordinate it moves; or, without the `control`
          capability, why not ("token refused", "control unavailable: <reason>"). Shown whenever the engine reported a state (ADR-078, design
          Runtime/17 §7.5): RuntimeTransport decides what that state allows. */}
      {controlKnown && (
        <span className="flex items-center gap-1.5">
          <span aria-hidden="true">·</span>
          <RuntimeTransport />
        </span>
      )}

      {/* Neither coordinate exists — no session, or one that is neither a database nor a capture. */}
      {!hasDatabase && !isProfiler && (
        <>
          <span aria-hidden="true">·</span>
          <span title="No session scope">—</span>
        </>
      )}

      {/* Breadcrumb (drill path) */}
      {crumbs.length > 0 && (
        <nav className="ml-auto flex min-w-0 items-center gap-1" aria-label="Selection breadcrumb">
          {crumbs.map((c, i) => (
            <span key={`${c.type}:${selectionRefLabel(c)}`} className="flex min-w-0 items-center gap-1">
              {i > 0 && <ChevronRight className="h-3 w-3 shrink-0 text-muted-foreground" />}
              <button
                type="button"
                onClick={() => select(c.type, c.ref)}
                title={`${c.type}: ${refLabel(c)}`}
                className={
                  'truncate rounded px-1 hover:bg-muted/60 hover:text-foreground ' +
                  (i === crumbs.length - 1 ? 'text-foreground' : 'text-muted-foreground')
                }
              >
                {refLabel(c)}
              </button>
            </span>
          ))}
        </nav>
      )}
    </div>
  );
}

/** Env-tag chip + a small click-to-pick menu (none/dev/staging/prod), persisted per file. */
function EnvTagPicker({
  value,
  disabled,
  onChange,
}: {
  value: EnvTag;
  disabled: boolean;
  onChange: (t: EnvTag) => void;
}) {
  const [open, setOpen] = useState(false);
  const ref = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (!open) return;
    const onClick = (e: MouseEvent) => {
      if (ref.current && !ref.current.contains(e.target as Node)) setOpen(false);
    };
    document.addEventListener('mousedown', onClick);
    return () => document.removeEventListener('mousedown', onClick);
  }, [open]);

  return (
    <div ref={ref} className="relative">
      <button
        type="button"
        disabled={disabled}
        onClick={() => setOpen((o) => !o)}
        title={disabled ? 'Open a file to tag its environment' : 'Set environment tag'}
        className={`rounded px-1.5 py-0.5 text-fs-xs font-semibold tracking-wide ${ENV_TAG_STYLE[value].chip} disabled:opacity-50`}
      >
        {ENV_TAG_STYLE[value].label}
      </button>
      {open && (
        <div className="absolute left-0 top-full z-[10000] mt-1 min-w-[7rem] rounded-md border border-border bg-card p-1 shadow-lg">
          {ENV_OPTIONS.map((opt) => (
            <button
              key={opt}
              type="button"
              onClick={() => {
                onChange(opt);
                setOpen(false);
              }}
              className={
                'flex w-full items-center gap-2 rounded px-2 py-1 text-left text-fs-sm hover:bg-muted/60 ' +
                (opt === value ? 'text-foreground' : 'text-muted-foreground')
              }
            >
              <span className={`h-2 w-2 rounded-full ${ENV_TAG_STYLE[opt].chip}`} aria-hidden="true" />
              {opt === 'none' ? 'No tag' : ENV_TAG_STYLE[opt].label}
            </button>
          ))}
        </div>
      )}
    </div>
  );
}
