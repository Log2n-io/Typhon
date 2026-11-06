/**
 * WebGL2 state-change probe (perf-trace, D21). Wraps the methods of ONE WebGL2 context instance and counts, per frame:
 * draw calls (instanced / non-instanced, with instance totals), program switches, texture binds, buffer and VAO binds,
 * uniform-buffer binds and updates, framebuffer binds, uniform uploads.
 *
 * It costs CPU (one extra call per GL call): enable it ONLY when the URL has `perfState=1` (perf-trace `--state-pass`),
 * never in the gating pass. Counts do not depend on vsync.
 *
 * Wiring (any engine; Babylon shown):
 *   if (new URLSearchParams(location.search).get('perfState') === '1') {
 *     const probe = new StateProbe((engine as unknown as { _gl: WebGL2RenderingContext })._gl);
 *     scene.onBeforeRenderObservable.add(() => probe.beginFrame());   // or at the top of your frame
 *     scene.onAfterRenderObservable.add(() => probe.endFrame());
 *     // perf-trace probe: { ...probe.last }   (keys prefixed `gl`)
 *   }
 * Install it before the first frame; `beginFrame` must bracket everything you want counted (shadow passes included).
 */

export interface StateCounts {
  glDraws: number;
  glDrawsInstanced: number;
  glDrawsNonInstanced: number;
  glInstances: number;
  glProgramSwitches: number;
  glTextureBinds: number;
  glBufferBinds: number;
  glVaoBinds: number;
  glUboBinds: number;
  glUboUpdates: number;
  glFramebufferBinds: number;
  glUniformUploads: number;
}

function zero(): StateCounts {
  return {
    glDraws: 0,
    glDrawsInstanced: 0,
    glDrawsNonInstanced: 0,
    glInstances: 0,
    glProgramSwitches: 0,
    glTextureBinds: 0,
    glBufferBinds: 0,
    glVaoBinds: 0,
    glUboBinds: 0,
    glUboUpdates: 0,
    glFramebufferBinds: 0,
    glUniformUploads: 0,
  };
}

type AnyFn = (...args: never[]) => unknown;

export class StateProbe {
  /** Counts of the last completed frame. */
  last: StateCounts = zero();
  private cur: StateCounts = zero();
  private program: WebGLProgram | null = null;

  constructor(gl: WebGL2RenderingContext | null) {
    if (!gl) {
      return;
    }
    const UNIFORM_BUFFER = gl.UNIFORM_BUFFER;
    const wrap = <K extends keyof WebGL2RenderingContext>(name: K, count: (...args: never[]) => void): void => {
      const orig = (gl[name] as unknown as AnyFn).bind(gl);
      (gl as unknown as Record<string, unknown>)[name] = (...args: never[]) => {
        count(...args);
        return orig(...args);
      };
    };
    const c = (): StateCounts => this.cur;
    wrap('drawArrays', () => {
      c().glDraws++;
      c().glDrawsNonInstanced++;
      c().glInstances++;
    });
    wrap('drawElements', () => {
      c().glDraws++;
      c().glDrawsNonInstanced++;
      c().glInstances++;
    });
    wrap('drawArraysInstanced', (...a: never[]) => {
      c().glDraws++;
      c().glDrawsInstanced++;
      c().glInstances += Number(a[3]);
    });
    wrap('drawElementsInstanced', (...a: never[]) => {
      c().glDraws++;
      c().glDrawsInstanced++;
      c().glInstances += Number(a[4]);
    });
    wrap('useProgram', (...a: never[]) => {
      const p = a[0] as unknown as WebGLProgram | null;
      if (p !== this.program) {
        c().glProgramSwitches++;
        this.program = p;
      }
    });
    wrap('bindTexture', () => {
      c().glTextureBinds++;
    });
    wrap('bindBuffer', (...a: never[]) => {
      if (Number(a[0]) === UNIFORM_BUFFER) {
        c().glUboBinds++;
      } else {
        c().glBufferBinds++;
      }
    });
    wrap('bindBufferBase', () => {
      c().glUboBinds++;
    });
    wrap('bindBufferRange', () => {
      c().glUboBinds++;
    });
    wrap('bufferSubData', (...a: never[]) => {
      if (Number(a[0]) === UNIFORM_BUFFER) {
        c().glUboUpdates++;
      }
    });
    wrap('bindVertexArray', () => {
      c().glVaoBinds++;
    });
    wrap('bindFramebuffer', () => {
      c().glFramebufferBinds++;
    });
    for (const name of Object.getOwnPropertyNames(Object.getPrototypeOf(gl) as object)) {
      if (/^uniform(Matrix)?[1-4]/.test(name)) {
        wrap(name as keyof WebGL2RenderingContext, () => {
          c().glUniformUploads++;
        });
      }
    }
  }

  beginFrame(): void {
    this.cur = zero();
  }

  endFrame(): void {
    this.last = this.cur;
  }
}
