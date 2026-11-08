// Reconnector (design §5, review M4 #3): after a session is over for good (4101 / transport gave up), logs in again with a
// fresh client until one delivers its spawn. Pure: the client factory and the clock are injected (R9), so it is tested.
//
// Each attempt: start() → a client; it is usable once its first full SELF set `spawn`. A client that closes BEFORE its
// spawn is dropped and retried (otherwise it would block every later attempt and the app would stay "reconnecting").
// Failures back off 0.5 s doubling to 10 s.

export interface Reconnectable {
  readonly closed: unknown;
  readonly spawn: unknown;
}

export class Reconnector<C extends Reconnectable> {
  private next: C | null = null;
  private busy = false;
  private at = 0;
  tries = 0;

  constructor(
    private readonly start: () => Promise<C>,
    private readonly now: () => number,
    private readonly onError: (tries: number, e: unknown) => void = () => {},
  ) {}

  /** Call once per frame. Returns the new client once it has its spawn, else null (keep waiting). */
  poll(): C | null {
    if (this.next && this.next.closed) {
      this.next = null; // closed before its spawn: drop it, retry after backoff
      this.schedule();
    }
    if (!this.next && !this.busy && this.now() >= this.at) {
      this.busy = true;
      this.tries++;
      this.start().then(
        (c) => {
          this.next = c;
          this.busy = false;
        },
        (e: unknown) => {
          this.onError(this.tries, e);
          this.schedule();
          this.busy = false;
        },
      );
    }
    return this.next && !this.next.closed && this.next.spawn ? this.next : null;
  }

  private schedule(): void {
    this.at = this.now() + Math.min(10_000, 250 * 2 ** this.tries);
  }
}
