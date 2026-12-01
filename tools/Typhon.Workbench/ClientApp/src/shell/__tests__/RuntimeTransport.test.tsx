// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';

const api = vi.hoisted(() => ({
  pause: vi.fn(async () => ({})),
  resume: vi.fn(async () => ({})),
  step: vi.fn(async () => ({})),
  scale: vi.fn(async () => ({})),
}));

vi.mock('@/api/generated/runtime/runtime', () => ({
  postApiSessionsSessionIdRuntimePause: api.pause,
  postApiSessionsSessionIdRuntimeResume: api.resume,
  postApiSessionsSessionIdRuntimeStep: api.step,
  postApiSessionsSessionIdRuntimeScale: api.scale,
}));

import RuntimeTransport from '@/shell/components/RuntimeTransport';
import { buildBaseCommands } from '@/shell/commands/baseCommands';
import { useSessionStore } from '@/stores/useSessionStore';
import { useRuntimeControlStore, type ControlState } from '@/stores/useRuntimeControlStore';

const RUNNING: ControlState = {
  runState: 'Running',
  allowed: true,
  controller: true,
  terminal: false,
  tickNumber: 120,
  scale: 1,
  unpaced: false,
  achievedScale: 1,
  stepsPending: 0,
  leaseMs: 10000,
  ackSeq: 0,
  reason: '',
  refused: false,
  remoteHold: false,
  tokenRefused: false,
  maxTimeScale: 64,
  controlOff: false,
  helloRefusal: '',
};

beforeEach(() => {
  useSessionStore.setState({ kind: 'attach', sessionId: 'sid', capabilities: ['profiler', 'control'] });
  useRuntimeControlStore.getState().apply(RUNNING);
  for (const fn of Object.values(api)) fn.mockClear();
});

afterEach(() => {
  cleanup();
  useRuntimeControlStore.getState().reset();
  useSessionStore.setState({ kind: 'none', sessionId: null, capabilities: [] });
});

describe('RuntimeTransport', () => {
  it('is absent without the control capability (AC 3.8)', () => {
    useSessionStore.setState({ capabilities: ['profiler'] });
    render(<RuntimeTransport />);
    expect(screen.queryByTestId('runtime-transport')).toBeNull();
  });

  it('says "token refused" when the engine allows control but refused the hello', () => {
    useSessionStore.setState({ capabilities: ['profiler'] });
    useRuntimeControlStore.getState().apply({ ...RUNNING, controller: false, refused: true, tokenRefused: true });
    render(<RuntimeTransport />);
    expect(screen.queryByTestId('runtime-transport')).toBeNull();
    expect(screen.getByTestId('runtime-token-refused').textContent).toContain('token refused');
  });

  it('says nothing while allowed but not yet answered (no "token refused" before the hello is answered)', () => {
    useSessionStore.setState({ capabilities: ['profiler'] });
    useRuntimeControlStore.getState().apply({ ...RUNNING, controller: false });
    render(<RuntimeTransport />);
    expect(screen.queryByTestId('runtime-token-refused')).toBeNull();
    expect(screen.queryByTestId('runtime-transport')).toBeNull();
  });

  it('is absent while the engine has not echoed a state', () => {
    useRuntimeControlStore.getState().reset();
    render(<RuntimeTransport />);
    expect(screen.queryByTestId('runtime-transport')).toBeNull();
  });

  it('renders the echoed state and sends a command without changing it', () => {
    render(<RuntimeTransport />);
    expect(screen.getByTestId('runtime-state').textContent).toBe('Running');
    expect(screen.getByTestId('runtime-tick').textContent).toBe('#120');

    fireEvent.click(screen.getByTestId('runtime-pause'));
    expect(api.pause).toHaveBeenCalledWith('sid');
    // No optimistic flip: the display waits for the engine's echo.
    expect(screen.getByTestId('runtime-state').textContent).toBe('Running');
    expect(screen.queryByTestId('runtime-resume')).toBeNull();
  });

  it('offers Resume and the lease warning once the engine reports itself held', async () => {
    useRuntimeControlStore.getState().apply({ ...RUNNING, runState: 'Paused', ackSeq: 1, remoteHold: true });
    render(<RuntimeTransport />);
    expect(screen.getByTestId('runtime-state').textContent).toBe('Paused');
    expect(screen.queryByTestId('runtime-pause')).toBeNull();
    expect(screen.getByTestId('runtime-lease-warning').getAttribute('title')).toMatch(/Disconnect resumes the engine/);

    fireEvent.click(screen.getByTestId('runtime-resume'));
    expect(api.resume).toHaveBeenCalledWith('sid');
    // The buttons are disabled while a command is in flight, so a double click is one command.
    await waitFor(() => expect((screen.getByTestId('runtime-step') as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(screen.getByTestId('runtime-step'));
    expect(api.step).toHaveBeenCalledWith('sid', { count: 1 });
  });

  it('sends speed changes, unpaced included', () => {
    render(<RuntimeTransport />);
    fireEvent.change(screen.getByTestId('runtime-speed'), { target: { value: '0.25' } });
    expect(api.scale).toHaveBeenCalledWith('sid', { scale: 0.25, unpaced: false });
    fireEvent.change(screen.getByTestId('runtime-speed'), { target: { value: 'unpaced' } });
    expect(api.scale).toHaveBeenCalledWith('sid', { unpaced: true });
  });

  it('disables every control in a terminal state', () => {
    useRuntimeControlStore.getState().apply({ ...RUNNING, runState: 'Faulted', terminal: true });
    render(<RuntimeTransport />);
    expect((screen.getByTestId('runtime-pause') as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByTestId('runtime-step') as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByTestId('runtime-speed') as HTMLSelectElement).disabled).toBe(true);
  });

  it('the compact mirror uses its own test ids and no tick readout', () => {
    render(<RuntimeTransport compact />);
    expect(screen.getByTestId('profiler-runtime-transport')).toBeTruthy();
    expect(screen.queryByTestId('profiler-runtime-tick')).toBeNull();
  });
});

describe('why there is no transport, and outcomes that are not success (review 3)', () => {
  it('says "control unavailable" with the engine’s reason when it does not allow control', () => {
    useSessionStore.setState({ capabilities: ['profiler'] });
    useRuntimeControlStore.getState().apply({
      ...RUNNING,
      allowed: false,
      controller: false,
      reason: 'Runtime control is off (Typhon:Profiler:AllowControl).',
    });
    render(<RuntimeTransport />);
    const chip = screen.getByTestId('runtime-control-unavailable');
    expect(chip.textContent).toContain('control unavailable: Runtime control is off');
    expect(chip.getAttribute('title')).toBe('Runtime control is off (Typhon:Profiler:AllowControl).');
    expect(screen.queryByTestId('runtime-transport')).toBeNull();
  });

  it('shows nothing for control off by configuration — a plain live attach (review 4)', () => {
    useSessionStore.setState({ capabilities: ['profiler'] });
    useRuntimeControlStore
      .getState()
      .apply({
        ...RUNNING,
        allowed: false,
        controller: false,
        controlOff: true,
        reason: 'Runtime control is off (Typhon:Profiler:AllowControl).',
      });
    render(<RuntimeTransport />);
    expect(screen.queryByTestId('runtime-control-unavailable')).toBeNull();
    expect(screen.queryByTestId('runtime-transport')).toBeNull();
  });

  it('a hello refused for another reason than the token says why, never "token refused" (review 4)', () => {
    useSessionStore.setState({ capabilities: ['profiler'] });
    useRuntimeControlStore
      .getState()
      .apply({
        ...RUNNING,
        controller: false,
        helloRefusal: 'Unsupported control protocol version 2: this engine speaks version 3.',
      });
    render(<RuntimeTransport />);
    expect(screen.getByTestId('runtime-control-unavailable').textContent).toContain('version 3');
    expect(screen.queryByTestId('runtime-token-refused')).toBeNull();
  });

  it('"no answer" clears once an echo acknowledges that command (review 4)', async () => {
    api.pause.mockResolvedValueOnce({ data: { seq: 7, acknowledged: false, state: null } } as never);
    render(<RuntimeTransport />);
    fireEvent.click(screen.getByTestId('runtime-pause'));
    await waitFor(() => expect(screen.getByTestId('runtime-outcome-timeout')).toBeTruthy());
    act(() => useRuntimeControlStore.getState().apply({ ...RUNNING, ackSeq: 6 }));
    expect(screen.getByTestId('runtime-outcome-timeout')).toBeTruthy();
    act(() => useRuntimeControlStore.getState().apply({ ...RUNNING, runState: 'Paused', ackSeq: 7 }));
    expect(screen.queryByTestId('runtime-outcome-timeout')).toBeNull();
  });

  it('shows a refused command from the engine’s echo', () => {
    useRuntimeControlStore.getState().apply({ ...RUNNING, ackSeq: 3, refused: true, reason: 'Time scale 100 refused' });
    render(<RuntimeTransport />);
    expect(screen.getByTestId('runtime-refused').textContent).toContain('refused: Time scale 100 refused');
  });

  it('an unacknowledged command reads as "no answer", never as done', async () => {
    api.pause.mockResolvedValueOnce({ data: { seq: 1, acknowledged: false, state: null } } as never);
    render(<RuntimeTransport />);
    fireEvent.click(screen.getByTestId('runtime-pause'));
    await waitFor(() => expect(screen.getByTestId('runtime-outcome-timeout').textContent).toContain('no answer'));
    expect(useRuntimeControlStore.getState().outcome?.message).toMatch(/no answer from the engine/);
  });

  it('a command that could not be sent reads as failed; the next success clears it', async () => {
    api.step.mockRejectedValueOnce(new Error('connection lost'));
    render(<RuntimeTransport />);
    fireEvent.click(screen.getByTestId('runtime-step'));
    await waitFor(() => expect(screen.getByTestId('runtime-outcome-failed')).toBeTruthy());
    fireEvent.click(screen.getByTestId('runtime-step'));
    await waitFor(() => expect(screen.queryByTestId('runtime-outcome-failed')).toBeNull());
  });

  it('offers only the speeds inside the engine’s advertised MaxTimeScale', () => {
    useRuntimeControlStore.getState().apply({ ...RUNNING, maxTimeScale: 4 });
    render(<RuntimeTransport />);
    const values = Array.from((screen.getByTestId('runtime-speed') as HTMLSelectElement).options).map((o) => o.value);
    expect(values).toContain('4');
    expect(values).toContain('0.25');
    expect(values).not.toContain('10');
    expect(values).not.toContain('0.1');
    expect(values).toContain('unpaced');
  });
});

describe('the disconnect warning (review 2)', () => {
  it('is shown only while the hold is the remote one, never for an application pause', () => {
    useRuntimeControlStore.getState().apply({ ...RUNNING, runState: 'Paused', remoteHold: false });
    render(<RuntimeTransport />);
    expect(screen.getByTestId('runtime-resume')).toBeTruthy();
    expect(screen.queryByTestId('runtime-lease-warning')).toBeNull();
  });
});

describe('runtime palette commands', () => {
  it('appear only with the control capability', () => {
    const ids = () => new Set(buildBaseCommands().map((c) => c.id));
    expect(ids().has('runtime-pause')).toBe(true);
    expect(ids().has('runtime-speed-0.25')).toBe(true);

    useSessionStore.setState({ capabilities: ['profiler'] });
    expect(ids().has('runtime-pause')).toBe(false);
    expect(ids().has('runtime-step-1')).toBe(false);
  });

  it('Step 1 sends a single-tick step', () => {
    const step = buildBaseCommands().find((c) => c.id === 'runtime-step-1');
    step!.action();
    expect(api.step).toHaveBeenCalledWith('sid', { count: 1 });
  });
});
