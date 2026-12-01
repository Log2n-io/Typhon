// @vitest-environment jsdom
import { beforeEach, describe, expect, it } from 'vitest';
import { sessionHasCapability, useSessionStore } from '@/stores/useSessionStore';
import { renderHook } from '@testing-library/react';
import { useDatabaseReleased } from '@/stores/useSessionStore';
import type { SessionDto } from '@/api/generated/model';

/**
 * The released-session fields (#621) and the capability selectors every ex-`kind === 'trace'` gate now routes through.
 *
 * Tested at the store rather than only through panels because the four migrated surfaces (Query Analyzer, Inspector
 * detail, Top Spans, call-tree scoping) all ask the same two questions — so the answers are worth pinning once,
 * directly, instead of inferring them from four render trees.
 */
const base: SessionDto = {
  sessionId: 'sess-1',
  kind: 'Open',
  state: 'Ready',
  filePath: 'C:/db/world.typhon',
};

beforeEach(() => {
  useSessionStore.getState().clearSession();
});

describe('useSessionStore — released fields', () => {
  it('records isReleased and the holder reason from the DTO', () => {
    useSessionStore.getState().setSession({
      ...base,
      isReleased: true,
      lifecycle: 'Released',
      reason: 'Database released to PID 4242 on BUILDBOX (since 2026-08-03 09:00:00Z).',
      capabilities: ['profiler'],
    });

    const s = useSessionStore.getState();
    expect(s.isReleased).toBe(true);
    expect(s.releasedReason).toContain('PID 4242');
  });

  it('clears the reason when the session is not released, so a stale banner can never render', () => {
    useSessionStore.getState().setSession({ ...base, isReleased: true, reason: 'held by PID 1' });
    expect(useSessionStore.getState().releasedReason).not.toBeNull();

    useSessionStore.getState().setSession({ ...base, isReleased: false, reason: 'held by PID 1', capabilities: ['database'] });
    const s = useSessionStore.getState();
    expect(s.isReleased).toBe(false);
    expect(s.releasedReason).toBeNull();
  });

  it('treats a missing isReleased as not released — an older server must not read as released', () => {
    useSessionStore.getState().setSession({ ...base, capabilities: ['database'] });
    expect(useSessionStore.getState().isReleased).toBe(false);
  });

  it('clearSession resets the released fields', () => {
    useSessionStore.getState().setSession({ ...base, isReleased: true, reason: 'x' });
    useSessionStore.getState().clearSession();

    const s = useSessionStore.getState();
    expect(s.isReleased).toBe(false);
    expect(s.releasedReason).toBeNull();
  });
});

describe('capability selectors — the replacement for kind checks', () => {
  it('an OPEN database with a capture attached can profile', () => {
    // The exact session the old `kind === 'trace' || 'attach'` test got wrong.
    useSessionStore.getState().setSession({ ...base, capabilities: ['database', 'profiler'] });

    const s = useSessionStore.getState();
    expect(s.kind).toBe('open');
    expect(sessionHasCapability(s, 'profiler')).toBe(true);
    expect(sessionHasCapability(s, 'database')).toBe(true);
  });

  it('a released session keeps profiler and loses database', () => {
    useSessionStore.getState().setSession({ ...base, isReleased: true, capabilities: ['profiler'] });

    const s = useSessionStore.getState();
    expect(sessionHasCapability(s, 'profiler')).toBe(true);
    expect(sessionHasCapability(s, 'database')).toBe(false);
  });

  it('a plain database cannot profile', () => {
    useSessionStore.getState().setSession({ ...base, capabilities: ['database'] });
    expect(sessionHasCapability(useSessionStore.getState(), 'profiler')).toBe(false);
  });
});

/**
 * The condition database-backed panels use to show a released state instead of an error (the Data Browser is the first
 * consumer). Both flags, not either alone — see the selector's own remarks.
 */
describe('useDatabaseReleased', () => {
  const released = () => renderHook(() => useDatabaseReleased()).result.current;

  it('is true for a released database', () => {
    useSessionStore.getState().setSession({ ...base, isReleased: true, capabilities: ['profiler'] });
    expect(released()).toBe(true);
  });

  it('is false for a live database', () => {
    useSessionStore.getState().setSession({ ...base, capabilities: ['database'] });
    expect(released()).toBe(false);
  });

  it('is false for an Attach session, which has no database to come back', () => {
    // `!hasDatabase` alone would be true here, and an attach session would render a released state forever.
    useSessionStore.getState().setSession({ ...base, kind: 'Attach', capabilities: ['profiler'] });
    expect(released()).toBe(false);
  });

  it('is false the moment the database capability returns, even before isReleased is cleared', () => {
    // Guards the reacquire instant: `isReleased` alone would hold panels in a released state after the data was already back.
    useSessionStore.setState({ isReleased: true, capabilities: ['database', 'profiler'] });
    expect(released()).toBe(false);
  });
});
