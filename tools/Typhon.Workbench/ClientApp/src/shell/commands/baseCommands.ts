import { deleteApiSessionsId } from '@/api/generated/sessions/sessions';
import { useSessionStore } from '@/stores/useSessionStore';
import { useThemeStore } from '@/stores/useThemeStore';
import { useDensityStore } from '@/stores/useDensityStore';
import { refreshResourceGraph } from '@/hooks/useResourceIndex';
import {
  toggleViewDataBrowser,
  toggleViewDataFlow,
  toggleViewEntityLifecycle,
  toggleViewDbMap,
  toggleViewDevFixture,
  toggleViewStorageHealth,
  toggleViewDetail,
  toggleViewLogs,
  toggleViewOptions,
  toggleViewPaletteDebug,
  toggleViewResourceTree,
  toggleViewSchemaExplorer,
  toggleViewSourcePreview,
  toggleViewSystemDag,
  toggleViewSystemsQueriesNav,
  openProfiles,
  openSourcePreviewForCurrentSpan,
  saveLayoutAsDefault,
  resetLayout,
} from './openSchemaBrowser';
import { buildProfilerPaletteCommands } from './profilerCommands';
import { buildRuntimePaletteCommands } from './runtimeCommands';
import { openQueryConsole, toggleViewQueryConsole } from './openQueryConsole';
import { toggleViewRealms } from './openRealms';
import { openIntegrity } from './openIntegrity';
import { openBackups } from './openBackups';
import { isViewVisible } from '@/shell/viewRegistry';
import type { ConnectTab } from '@/shell/dialogs/ConnectDialog';

export interface CommandItem {
  id: string;
  label: string;
  keywords?: string;
  action: () => void;
  // Dockview component id of the view this command opens/drives, when it is bound to one. Commands whose
  // view is gated off (Stage 0) are filtered out of the palette; shell commands leave this undefined.
  viewId?: string;
}

/**
 * Connect-dialog opener. MenuBar mounts the dialog and registers its tab-aware open callback here so
 * palette commands can trigger it without prop-drilling. Same pattern as {@link registerOpenSaveReplay}.
 */
let registeredOpenConnect: ((tab: ConnectTab) => void) | null = null;

export function registerOpenConnect(fn: ((tab: ConnectTab) => void) | null): void {
  registeredOpenConnect = fn;
}

/** Open the Connect dialog on a given tab. Exported so blocked-state banners can offer a forward action. */
export function openConnect(tab: ConnectTab): void {
  registeredOpenConnect?.(tab);
}

export function buildBaseCommands(): CommandItem[] {
  const { sessionId, clearSession, kind, capabilities } = useSessionStore.getState();
  const sessionScope = { kind, capabilities };
  const { toggle: toggleTheme } = useThemeStore.getState();

  const closeSession = () => {
    if (!sessionId) return;
    deleteApiSessionsId(sessionId).then(clearSession).catch(() => {});
  };

  const commands: CommandItem[] = [
    { id: 'open-file',     label: 'Open Typhon Database…',    keywords: 'open typhon file database', action: () => openConnect('known') },
    { id: 'open-recent',   label: 'Open Recent',              keywords: 'recent file',       action: () => openConnect('recent') },
    { id: 'attach',        label: 'Attach…',                  keywords: 'attach engine',     action: () => openConnect('attach') },
    { id: 'close-session', label: 'Close Session',            keywords: 'close disconnect',  action: closeSession },
    { id: 'refresh-graph', label: 'Refresh Resource Graph',   keywords: 'refresh reload tree', action: refreshResourceGraph },
    // (Stage 2 / GAP-02: the schema-archetypes/indexes/relationships toggle commands were removed with the
    //  four Schema* panels — those facts now live in the Component Inspector tabs.)
    { id: 'toggle-view-system-dag',           label: 'Toggle View System DAG',              keywords: 'system dag scheduler topology phases rfc07', action: toggleViewSystemDag, viewId: 'SystemDag' },
    { id: 'toggle-view-data-flow',            label: 'Toggle View Data Flow',               keywords: 'data flow timeline matrix marey tracks granularity bars access heatmap systems components', action: toggleViewDataFlow, viewId: 'DataFlow' },
    { id: 'toggle-view-entity-lifecycle',      label: 'Toggle View Entity Lifecycle',        keywords: 'entity lifecycle spawn destroy cohort born created deleted alive survivors storm', action: toggleViewEntityLifecycle, viewId: 'EntityLifecycle' },
    { id: 'toggle-view-dbmap',                label: 'Toggle View Database File Map',       keywords: 'database file map storage layout pages hilbert fragmentation disk', action: toggleViewDbMap, viewId: 'DbMap' },
    { id: 'toggle-view-storage-health',       label: 'Open Storage Health',                 keywords: 'storage health dashboard segments occupancy dirty reclaimable fragmentation wal disk aggregate', action: toggleViewStorageHealth, viewId: 'StorageHealth' },
    { id: 'toggle-view-dev-fixture',          label: 'Create sample database',              keywords: 'sample playground dev fixture database generate preset advanced destination folder', action: toggleViewDevFixture, viewId: 'DevFixture' },
    { id: 'check-integrity',                  label: 'Check database integrity…',           keywords: 'integrity check scan repair corrupt damage checksum crc verify recover fix broken unopenable loss', action: () => openIntegrity(), viewId: 'Integrity' },
    { id: 'open-backups',                     label: 'Backups…',                            keywords: 'backup restore snapshot point drill verify retention compact recover pitr store archive wal', action: () => openBackups(), viewId: 'Backups' },
    { id: 'profiles',                         label: 'Open Profile Sessions',               keywords: 'profile sessions profiles profiling captures traces recordings database', action: openProfiles, viewId: 'Profiles' },
    { id: 'data-browser',                     label: 'Open Data Browser',                   keywords: 'data browser entities components values inspect crud rows', action: () => toggleViewDataBrowser(), viewId: 'DataBrowserEntities' },
    { id: 'toggle-view-realms',                label: 'Toggle View Realms',                  keywords: 'realms realm worlds world catalog grid cell size bounds interior planet space dungeon generation navigator', action: toggleViewRealms, viewId: 'Realms' },
    { id: 'open-query-console',               label: 'Open Query Console',                  keywords: 'query console author run dsl chip filter where archetype indexed', action: () => openQueryConsole(), viewId: 'QueryConsole' },
    { id: 'toggle-view-query-console',        label: 'Toggle View Query Console',           keywords: 'query console author run dsl chip filter where archetype indexed', action: toggleViewQueryConsole, viewId: 'QueryConsole' },
    { id: 'toggle-view-schema-explorer',      label: 'Toggle View Schema',               keywords: 'schema explorer components archetypes browse open session workspace center default panel', action: toggleViewSchemaExplorer, viewId: 'SchemaExplorer' },
    { id: 'toggle-view-systems-queries-nav',  label: 'Toggle View Systems & Queries',    keywords: 'systems queries navigator profiler trace attach sidebar left edge default panel scheduling', action: toggleViewSystemsQueriesNav, viewId: 'SystemsQueriesNav' },
    { id: 'toggle-view-resource-tree',        label: 'Toggle View Resource Tree',        keywords: 'resource tree sidebar explorer',              action: toggleViewResourceTree, viewId: 'ResourceTree' },
    { id: 'toggle-view-detail',               label: 'Toggle View Detail',               keywords: 'detail inspector selection',                  action: toggleViewDetail },
    { id: 'toggle-view-logs',                 label: 'Toggle View Logs',                 keywords: 'logs log console output messages bottom',     action: toggleViewLogs },
    { id: 'toggle-view-options',              label: 'Toggle View Options',              keywords: 'options preferences settings editor',         action: toggleViewOptions },
    { id: 'toggle-view-source-preview',       label: 'Toggle View Source Preview',       keywords: 'source preview code file line attribution profiler', action: toggleViewSourcePreview, viewId: 'SourcePreview' },
    { id: 'show-source-current-span', label: 'Show Source for Current Span', keywords: 'source preview profiler span go to attribution', action: openSourcePreviewForCurrentSpan, viewId: 'SourcePreview' },
    { id: 'save-layout-as-default', label: 'Save Layout as Default', keywords: 'layout default template save', action: saveLayoutAsDefault },
    { id: 'reset-layout', label: 'Reset Layout to Default', keywords: 'reset layout default restore panels dock recover lost', action: resetLayout },
    { id: 'toggle-theme',  label: 'Toggle Dark / Light Mode', keywords: 'theme dark light',  action: toggleTheme },
    { id: 'cycle-density', label: 'Cycle Density (Compact / Normal / Comfortable)', keywords: 'density compact normal comfortable rows spacing font size', action: () => useDensityStore.getState().cycle() },
    // PaletteDebug is a dev-only color-swatch view — present only in DEBUG/dev builds (IA §9.1/§9.4).
    ...(import.meta.env.DEV
      ? [{ id: 'debug-color-palettes', label: 'Debug: Color Palettes', keywords: 'debug color colour palette palettes swatches dev', action: toggleViewPaletteDebug }]
      : []),
    ...buildProfilerPaletteCommands(),
    // Runtime control (ADR-078) — only while the session can actually drive its engine, so the palette never offers a dead command.
    ...(capabilities.includes('control') ? buildRuntimePaletteCommands() : []),
    { id: 'reload',        label: 'Reload',                   keywords: 'refresh',           action: () => location.reload() },
  ];

  // Show a command only when its bound view is BOTH feature-active AND in scope for the current session kind
  // (IA §5.1) — so a view-toggle the session can't actually open is absent from the palette, mirroring the View
  // menu. Non-view (shell) commands have no viewId → scope `any` → always kept. Single source of truth for the
  // session scope is `viewRegistry.VIEW_SESSION_SCOPE`, shared with the menu.
  return commands.filter((c) => isViewVisible(c.viewId, sessionScope));
}
