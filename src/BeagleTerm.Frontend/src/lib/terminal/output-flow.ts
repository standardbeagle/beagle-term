/**
 * Flow control for a live terminal: tells the daemon how much output xterm has consumed
 * (`process:ack-output {bytes}`), so it can stop reading the PTY while too much is outstanding
 * (PtyOutputPump's credit window), and says when it will ack no more (`{stop: true}`).
 *
 * Without it nothing pushes back between a program and its window. Measured under a 16 MB flood
 * (tests/playwright/tests/perf-pty-throughput.spec.ts): ConPTY delivered 4.5 MB/s, xterm parsed
 * 2.7 MB/s, and when Ctrl+C landed 8.6 MB was already on its way — four seconds of output after
 * the program had died.
 *
 * Why acks and not "I am behind" / "I caught up" messages from here: the page can only see its
 * OWN backlog, and the bytes that matter may be somewhere else. When the page drains its socket
 * slower than xterm parses, xterm is never behind, nothing is ever reported, and the backlog
 * grows in the GUI backend's per-client queue until it overflows and drops the page — which is
 * what the state-message version of this did. The daemon counts what it sent and this counts what
 * was consumed, so the difference covers every hop in between.
 *
 * Acks are batched (every {@link ACK_EVERY_BYTES}) — far below the daemon's window (512 KB), so the
 * reader never waits on a batch that has been parsed but not yet sent. Drift is the daemon's
 * problem by design: it resets per claim and turns flow control off when acks stop, so a lost
 * ack costs the old behaviour, never a stuck program.
 */

export const ACK_EVERY_BYTES = 64 * 1024;

export interface OutputFlow {
  /** Bytes whose write callback has run (xterm has parsed them). */
  parsed(bytes: number): void;
  /** Parsed but not yet acknowledged (tests, diagnostics). */
  readonly pending: number;
  /**
   * Nothing more will be written (exit, unmount). Tells the daemon to stop counting — unless
   * `notify` is false, for a process that is gone and has no reader left to free.
   */
  end(notify?: boolean): void;
}

/**
 * `ack(0)` is sent at once: the first ack is what turns the daemon's window on, so a terminal
 * that has not started acking is never throttled.
 */
export function createOutputFlow(
  ack: (bytes: number) => void,
  stop: () => void,
  every: number = ACK_EVERY_BYTES
): OutputFlow {
  let pending = 0;
  let ended = false;
  ack(0);

  return {
    parsed(bytes) {
      if (ended) return;
      pending += bytes;
      if (pending >= every) {
        const n = pending;
        pending = 0;
        ack(n);
      }
    },
    get pending() {
      return pending;
    },
    end(notify = true) {
      if (ended) return;
      ended = true;
      pending = 0;
      if (notify) stop();
    }
  };
}
