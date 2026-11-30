// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, renderHook } from '@testing-library/react';

const sse = vi.hoisted(() => ({
  url: undefined as string | null | undefined,
  listeners: {} as Record<string, (data: unknown) => void>,
}));

vi.mock('@/hooks/streams/useEventSource', () => ({
  useEventSource: (url: string | null, listeners: Record<string, (data: unknown) => void>) => {
    sse.url = url;
    sse.listeners = listeners;
    return 'open';
  },
}));

const api = vi.hoisted(() => ({
  getApiSessionsId: vi.fn(async (_id: string) => ({ data: {} as unknown })),
}));

vi.mock('@/api/generated/sessions/sessions', () => ({
  getApiSessionsId: api.getApiSessionsId,
}));

import { useRuntimeControlStream } from '@/hooks/runtime/useRuntimeControlStream';
import { useSessionStore } from '@/stores/useSessionStore';
import { useRuntimeControlStore } from '@/stores/useRuntimeControlStore';

const DTO = {
  runState: 'Paused',
  allowed: true,
  controller: true,
  terminal: false,
  tickNumber: 5,
  scale: 1,
  unpaced: false,
  achievedScale: 1,
  stepsPending: 0,
  leaseMs: 10000,
  ackSeq: 3,
  reason: '',
};

beforeEach(() => {
  useRuntimeControlStore.getState().reset();
  sse.url = undefined;
});

afterEach(() => useSessionStore.setState({ kind: 'none', sessionId: null, capabilities: [], isWatchingLive: false }));

describe('useRuntimeControlStream', () => {
  it('subscribes only while the session watches a live engine — before the control capability exists', () => {
    useSessionStore.setState({ kind: 'open', sessionId: 'sid', capabilities: ['database'], isWatchingLive: false });
    const { rerender } = renderHook(() => useRuntimeControlStream());
    expect(sse.url).toBeNull();

    act(() => useSessionStore.setState({ kind: 'attach', capabilities: ['profiler'] }));
    rerender();
    expect(sse.url).toBe('/api/sessions/sid/runtime/stream');
  });

  it('is the store’s writer: an echo sets the state and an empty one clears it', () => {
    useSessionStore.setState({ kind: 'attach', sessionId: 'sid', capabilities: ['profiler', 'control'] });
    renderHook(() => useRuntimeControlStream());

    act(() => sse.listeners.control({ control: DTO }));
    expect(useRuntimeControlStore.getState().state?.runState).toBe('Paused');

    act(() => sse.listeners.control({}));
    expect(useRuntimeControlStore.getState().state).toBeNull();
  });
});

describe('useRuntimeControlStream — capabilitiesChanged (review 2)', () => {
  it('never writes a re-read that lands after a session switch, and swallows a failed one', async () => {
    let resolveStale: (v: { data: unknown }) => void = () => {};
    api.getApiSessionsId.mockImplementationOnce(() => new Promise((r) => (resolveStale = r)));
    const setSession = vi.spyOn(useSessionStore.getState(), 'setSession');
    useSessionStore.setState({ kind: 'attach', sessionId: 'sid-A', capabilities: ['profiler'] });
    renderHook(() => useRuntimeControlStream());

    act(() => sse.listeners.capabilitiesChanged({}));
    useSessionStore.setState({ sessionId: 'sid-B' }); // the user switched sessions while the re-read was in flight
    await act(async () => resolveStale({ data: { sessionId: 'sid-A' } }));
    expect(setSession).not.toHaveBeenCalled();

    api.getApiSessionsId.mockImplementationOnce(async () => {
      throw new Error('network down');
    });
    useSessionStore.setState({ sessionId: 'sid-A' });
    await act(async () => sse.listeners.capabilitiesChanged({}));
    expect(setSession).not.toHaveBeenCalled(); // and no unhandled rejection
    setSession.mockRestore();
  });
});
