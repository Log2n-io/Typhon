// AckMapper: the wire's u16 MoveCmd seq ↔ the predictor's unbounded seq (design §5, review M4 #1, #4). Pure, tested.
//
// The SDK numbers MoveCmds with a u16 that wraps (CommandQueue: (seq + 1) & 0xffff) and restarts per session; SELF's
// AckSeq is the same u16. The predictor counts 1, 2, 3, … per session and never wraps. This class keeps ONE unwrapped copy
// of the SDK counter and the fixed offset between the two counters, so a wrap (every 65 536 sends, ~36 min at 30 Hz)
// changes nothing. Only accepted sends are recorded: the caller predicts a tick only after the SDK accepted its input,
// so the two counters advance together by construction.

export class AckMapper {
  /** Unwrapped SDK seq of the last accepted send; NaN before the first of the session. */
  private sdkFull = NaN;
  /** sdkFull − predictor seq, fixed at the first send of the session. */
  private offset = NaN;
  /** Sends whose SDK seq did not follow the previous one by exactly 1 (a protocol drift: counted, re-based). */
  mismatches = 0;

  /** Forgets everything: a new session (the SDK counter restarts). */
  reset(): void {
    this.sdkFull = NaN;
    this.offset = NaN;
  }

  get started(): boolean {
    return !Number.isNaN(this.sdkFull);
  }

  /** Records an accepted send: `sdkSeq` (u16, what the SDK returned) carries the input the predictor will number `predSeq`. */
  onSent(sdkSeq: number, predSeq: number): void {
    if (Number.isNaN(this.sdkFull)) {
      this.sdkFull = sdkSeq;
      this.offset = sdkSeq - predSeq;
      return;
    }
    this.sdkFull += (sdkSeq - this.sdkFull) & 0xffff; // forward distance on the u16 circle
    if (this.sdkFull - predSeq !== this.offset) {
      this.mismatches++;
      this.offset = this.sdkFull - predSeq;
    }
  }

  /**
   * The predictor seq of a u16 ack, or NaN when nothing was sent this session. The ack is at most 2^15 behind the last send
   * (the server's queue holds at most 8), so the nearest-behind unwrap is exact.
   */
  toPredictor(ack16: number): number {
    if (Number.isNaN(this.sdkFull)) return NaN;
    const full = this.sdkFull - ((this.sdkFull - ack16) & 0xffff);
    return full - this.offset;
  }
}
