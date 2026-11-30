import { beforeEach, describe, expect, it } from 'vitest';
import type { ControlStateDto } from '@/api/generated/model';
import { formatScale, isHeld, toControlState, useRuntimeControlStore } from '@/stores/useRuntimeControlStore';

const DTO: ControlStateDto = {
  runState: 'Paused',
  allowed: true,
  controller: true,
  terminal: false,
  tickNumber: '9007199254740',
  scale: 0.25,
  unpaced: false,
  achievedScale: '0.24',
  stepsPending: 0,
  leaseMs: 10000,
  ackSeq: 7,
  reason: null,
};

describe('toControlState', () => {
  it('normalises 64-bit numeric strings and null reasons', () => {
    const s = toControlState(DTO);
    expect(s).not.toBeNull();
    expect(s!.tickNumber).toBe(9007199254740);
    expect(s!.achievedScale).toBeCloseTo(0.24);
    expect(s!.reason).toBe('');
    expect(s!.runState).toBe('Paused');
  });

  it('maps a missing state to null (the engine is gone or predates control)', () => {
    expect(toControlState(null)).toBeNull();
    expect(toControlState(undefined)).toBeNull();
  });
});

describe('useRuntimeControlStore', () => {
  beforeEach(() => useRuntimeControlStore.getState().reset());

  it('holds exactly the last echoed state, including a null that clears it', () => {
    const { apply } = useRuntimeControlStore.getState();
    apply(toControlState(DTO));
    expect(useRuntimeControlStore.getState().state?.ackSeq).toBe(7);
    apply(toControlState({ ...DTO, runState: 'Running', ackSeq: 8 }));
    expect(useRuntimeControlStore.getState().state?.runState).toBe('Running');
    apply(null);
    expect(useRuntimeControlStore.getState().state).toBeNull();
  });
});

describe('isHeld / formatScale', () => {
  it('treats Paused and Stepping as held, nothing else', () => {
    const base = toControlState(DTO)!;
    expect(isHeld(base)).toBe(true);
    expect(isHeld({ ...base, runState: 'Stepping' })).toBe(true);
    expect(isHeld({ ...base, runState: 'Running' })).toBe(false);
    expect(isHeld({ ...base, runState: 'Faulted' })).toBe(false);
    expect(isHeld(null)).toBe(false);
  });

  it('labels speeds as the transport shows them', () => {
    expect(formatScale({ scale: 1, unpaced: false })).toBe('×1');
    expect(formatScale({ scale: 0.25, unpaced: false })).toBe('×0.25');
    expect(formatScale({ scale: 10, unpaced: false })).toBe('×10');
    expect(formatScale({ scale: 0, unpaced: true })).toBe('unpaced');
  });
});
