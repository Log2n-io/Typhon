import { useEffect, useMemo } from 'react';
import { getApiSessionsId } from '@/api/generated/sessions/sessions';
import type { ControlStateDto } from '@/api/generated/model';
import { useEventSource } from '@/hooks/streams/useEventSource';
import { useLiveStreamSession, useSessionStore } from '@/stores/useSessionStore';
import { toControlState, useRuntimeControlStore } from '@/stores/useRuntimeControlStore';
import { logWarn } from '@/stores/useLogStore';

/**
 * Subscribes to `GET /api/sessions/{id}/runtime/stream` (ADR-078) while the session watches a live engine, and feeds the engine's echoed control
 * state into {@link useRuntimeControlStore} — its single writer.
 *
 * Mounted once, by the Context Bar, because the transport is always on screen while the Profiler panel (and its stream) may not be. Gated on
 * "live", not on the `control` capability: the capability is earned a few milliseconds after attach, when the engine accepts the token, and the
 * `capabilitiesChanged` that announces it travels on exactly this stream — gating the subscription on the capability would wait for a message only
 * the subscription can deliver.
 *
 * Holding this subscription open is also what keeps a remote hold's lease alive server-side: close the last tab and the engine resumes after the
 * lease, which is the point.
 */
export function useRuntimeControlStream(): void {
  const sessionId = useSessionStore((s) => s.sessionId);
  const live = useLiveStreamSession();
  const apply = useRuntimeControlStore((s) => s.apply);

  const listeners = useMemo(
    () => ({
      control: (data: { control?: ControlStateDto | null }) => apply(toControlState(data.control)),
      // A re-read rather than a payload: the session projection stays the one place the capability set is computed.
      capabilitiesChanged: () => {
        if (sessionId == null) return;
        getApiSessionsId(sessionId)
          .then((r) => {
            // The re-read can land after a session switch: never write one session's projection over another's (review 2).
            if (useSessionStore.getState().sessionId === sessionId) {
              useSessionStore.getState().setSession(r.data);
            }
          })
          .catch((err: unknown) => {
            logWarn('Could not re-read the session after a capability change', { sessionId, error: String(err) });
          });
      },
    }),
    [apply, sessionId],
  );

  // A state from the previous session or engine must never survive into the next one.
  useEffect(() => {
    apply(null);
  }, [apply, sessionId, live]);

  useEventSource(live && sessionId ? `/api/sessions/${sessionId}/runtime/stream` : null, listeners);
}
