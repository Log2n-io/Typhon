// Twin of Mmorpg.Motor/MotorTypes.cs. Same names (camelCase), same values.

export const MoveButtons = { None: 0, Walk: 1, Jump: 2 } as const;
export const MoveMode = { Ground: 0, Air: 1, Swim: 2 } as const;
export const MoverFlags = { None: 0, Fell: 1, Mounted: 2 } as const;
export const StepFlags = {
  None: 0,
  Grounded: 1,
  SteepSlide: 2,
  Blocked: 4,
  IterationCap: 8,
  Fell: 16,
  Landed: 32,
  LeftGround: 64,
  Jumped: 128,
  HitWall: 256,
  Depenetrated: 512,
  SlideCap: 1024,
  Ceiling: 2048,
  Wading: 4096,
  Swimming: 8192,
  Wedged: 16384,
} as const;

/** One input frame: forward/strafe ∈ {−1, 0, 1} (strafe + = right); facing any non-zero vector, float32 values (README §2). */
export interface MoveInput {
  forward: number;
  strafe: number;
  buttons: number;
  fx: number;
  fz: number;
}

/** The whole replicated state: float32 values (Math.fround) + enums (D8). Mutated in place by step (zero allocation). */
export interface MoverState {
  x: number;
  y: number;
  z: number;
  vx: number;
  vy: number;
  vz: number;
  fx: number;
  fz: number;
  mode: number;
  flags: number;
}

/** Diagnostics of one step; reused by the caller (zero allocation). */
export interface StepResult {
  flags: number;
  segments: number;
}

export interface MotorParams {
  dt: number;
  radius: number;
  height: number;
  stepUp: number;
  snapDown: number;
  slopeCos: number;
  runForward: number;
  runStrafe: number;
  runBack: number;
  walkFactor: number;
  groundAccel: number;
  groundDecel: number;
  airAccel: number;
  gravity: number;
  jumpHeight: number;
  terminalSpeed: number;
  killY: number;
  swimDepth: number;
  wadeDepth: number;
  wadeFactor: number;
  swimSpeed: number;
  swimRise: number;
  mountForward: number;
  mountStrafe: number;
  mountBack: number;
  mountSlopeCos: number;
}

export function defaultParams(): MotorParams {
  return {
    dt: 1.0 / 30.0,
    radius: 0.35,
    height: 1.9,
    stepUp: 0.45,
    snapDown: 0.45,
    slopeCos: 0.7071067811865476,
    runForward: 6.0,
    runStrafe: 4.5,
    runBack: 2.5,
    walkFactor: 0.5,
    groundAccel: 30.0,
    groundDecel: 40.0,
    airAccel: 5.0,
    gravity: 20.0,
    jumpHeight: 1.1,
    terminalSpeed: 50.0,
    killY: -1000.0,
    swimDepth: 1.3,
    wadeDepth: 0.6,
    wadeFactor: 0.6,
    swimSpeed: 3.0,
    swimRise: 2.0,
    mountForward: 14.0,
    mountStrafe: 5.0,
    mountBack: 4.0,
    mountSlopeCos: 0.766044443118978,
  };
}

export function newState(): MoverState {
  return { x: 0, y: 0, z: 0, vx: 0, vy: 0, vz: 0, fx: 0, fz: -1, mode: MoveMode.Air, flags: MoverFlags.None };
}

export function newResult(): StepResult {
  return { flags: 0, segments: 0 };
}
