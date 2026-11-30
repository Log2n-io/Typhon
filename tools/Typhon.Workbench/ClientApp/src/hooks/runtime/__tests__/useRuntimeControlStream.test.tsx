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

vi.mock('@/api/generated/sessions/sessions', () => ({
  getApiSessionsId: vi.fn(async () => ({ data: {} })),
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
