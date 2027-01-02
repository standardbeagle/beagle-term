import { tick } from 'svelte';

/** `seq`: the frame's ring sequence, when the process is a pipes process (see ProcessOutputPayload). */
type OutputCallback = (data: Uint8Array, seq?: number) => void;

/** One frame buffered before its consumer subscribed: the bytes, and the seq it arrived with. */
interface EarlyChunk { bytes: Uint8Array; seq?: number }

/** How long {@link createProcessOutput}'s `whenRendered` waits for output to be consumed and laid out. */
export const WHEN_RENDERED_BOUND_MS = 2_000;

/**
 * How many distinct processes may hold a pre-subscription buffer at once. Output now buffers
 * for ids this store has not seen yet (see the process:output handler), so without a ceiling a
 * long-lived session that spawns and discards many processes could accumulate buffers nobody
 * ever claims. On overflow the OLDEST buffer is dropped — Map preserves insertion order, and
 * the oldest unclaimed one is the least likely to still be waiting for a consumer.
 */
export const MAX_BUFFERED_PROCESSES = 32;

/** What processes print, on its way to the components that show it: kept until one listens, then handed on in order. */
export function createProcessOutput() {
  const outputListeners = new Map<string, Set<OutputCallback>>();

  // Output a process emits before its consumer subscribes.
  //
  // A consumer can only call onOutput() once it knows the processId, which it learns from
  // process:spawned — a full round trip after the process is already running and writing.
  // Anything written in that window used to be dropped, because process:output with no
  // listener simply returned. A CLI that announces itself immediately (Claude's stream-json
  // `system/init` line, which is what flips the chat from "Starting..." to connected) lost
  // exactly the message the consumer was waiting for, and the panel hung forever.
  const earlyOutput = new Map<string, EarlyChunk[]>();

  /**
   * The seq of the last frame each process's listeners consumed (pipes processes only). It is the
   * LAST one, not the highest: an attach replays a pipes ring from the top with its own numbers,
   * so during a replay this goes back down, and a completion that arrives meanwhile waits for the
   * replay to reach it. Recorded after the listeners return — the chat parses synchronously, so by
   * then the frame's lines are in its state. Dropped when the last listener goes.
   */
  const consumedSeqs = new Map<string, number>();

  /** Waiters for {@link whenRendered}, per process: each is re-checked on every consumed frame. */
  const seqWaiters = new Map<string, Set<{ seq: number; settle: (consumed: boolean) => void }>>();

  function noteConsumed(processId: string, seq: number | undefined): void {
    if (seq === undefined) return;
    consumedSeqs.set(processId, seq);
    const waiters = seqWaiters.get(processId);
    if (!waiters) return;
    for (const w of [...waiters]) if (seq >= w.seq) w.settle(true);
  }

  /** Nothing is listening any more: every waiter for the process gives up at once. */
  function abandonSeqWaiters(processId: string): void {
    const waiters = seqWaiters.get(processId);
    if (!waiters) return;
    for (const w of [...waiters]) w.settle(false);
  }

  /**
   * Cap on buffered pre-subscription bytes per process. Generous next to a greeting banner,
   * small enough that a chatty process nobody ever attaches to cannot grow without bound.
   * On overflow the OLDEST chunks are dropped: a truncated tail is recoverable, but losing
   * the handshake at the head defeats the buffer's purpose.
   */
  const MAX_EARLY_OUTPUT_BYTES = 256 * 1024;

  /**
   * Processes whose pre-subscription output lost bytes — chunks dropped for the byte cap, or the
   * whole buffer evicted for the process cap. Replaying what is left would show a screen with a
   * hole in it (for a full-screen program, usually the very bytes that drew it), so the subscriber
   * is told instead ({@link onOutput}'s `onGap`) and repaints from the daemon's screen. Bounded
   * like the buffers themselves; claimed once.
   */
  const earlyLoss = new Set<string>();

  function noteEarlyLoss(processId: string): void {
    earlyLoss.delete(processId);
    earlyLoss.add(processId);
    while (earlyLoss.size > MAX_BUFFERED_PROCESSES * 2) {
      const oldest = earlyLoss.values().next().value;
      if (oldest === undefined) break;
      earlyLoss.delete(oldest);
    }
  }

  function bufferEarlyOutput(processId: string, bytes: Uint8Array, seq?: number): void {
    if (!earlyOutput.has(processId) && earlyOutput.size >= MAX_BUFFERED_PROCESSES) {
      const oldest = earlyOutput.keys().next().value;
      if (oldest !== undefined) {
        earlyOutput.delete(oldest);
        noteEarlyLoss(oldest);
      }
    }
    const chunks = earlyOutput.get(processId) ?? [];
    chunks.push({ bytes, seq });

    let total = chunks.reduce((sum, c) => sum + c.bytes.length, 0);
    while (total > MAX_EARLY_OUTPUT_BYTES && chunks.length > 1) {
      total -= chunks.shift()!.bytes.length;
      noteEarlyLoss(processId);
    }

    earlyOutput.set(processId, chunks);
  }

  /** A frame arrived: to whoever listens, else kept for the first who does. */
  function deliver(processId: string, bytes: Uint8Array, seq: number | undefined): void {
    const listeners = outputListeners.get(processId);
    if (listeners && listeners.size > 0) {
      listeners.forEach((cb) => cb(bytes, seq));
      noteConsumed(processId, seq);
    } else {
      bufferEarlyOutput(processId, bytes, seq);
    }
  }

  /**
   * Resolves true once this page has consumed the process's output through `outputSeq` and laid
   * it out (a `tick()` and one animation frame after the frame's listeners returned). Resolves
   * false — the output was not watched — at once when the document is hidden or nothing is
   * subscribed to the process, and otherwise when {@link WHEN_RENDERED_BOUND_MS} passes first.
   * Never delays anything authoritative: it only says whether a measurement can be taken.
   */
  function whenRendered(processId: string, outputSeq: number): Promise<boolean> {
    if (typeof document !== 'undefined' && document.hidden) return Promise.resolve(false);
    if (!outputListeners.get(processId)?.size) return Promise.resolve(false);
    return new Promise<boolean>((resolve) => {
      let done = false;
      const timer = setTimeout(() => finish(false), WHEN_RENDERED_BOUND_MS);
      const waiter = {
        seq: outputSeq,
        settle: (consumed: boolean) => {
          unregister();
          if (!consumed) { finish(false); return; }
          // Consumed: the chat's state is set; let the DOM catch up, then one frame paints it.
          void tick().then(() => {
            if (done) return;
            if (typeof requestAnimationFrame === 'function') requestAnimationFrame(() => finish(true));
            else finish(true);
          });
        }
      };
      function unregister() {
        const set = seqWaiters.get(processId);
        set?.delete(waiter);
        if (set && set.size === 0) seqWaiters.delete(processId);
      }
      function finish(ok: boolean) {
        if (done) return;
        done = true;
        clearTimeout(timer);
        unregister();
        resolve(ok);
      }
      if ((consumedSeqs.get(processId) ?? -1) >= outputSeq) { waiter.settle(true); return; }
      const set = seqWaiters.get(processId) ?? new Set();
      set.add(waiter);
      seqWaiters.set(processId, set);
    });
  }

  /**
   * `onGap`: called (after the replay) when what this store held for the process before anyone
   * subscribed is not all it said — see {@link earlyLoss}. A terminal answers it by repainting
   * from the daemon's screen (`processStore.resyncProcess`); a pipes consumer, whose ring is replayed from
   * the top on attach anyway, can ignore it.
   */
  function onOutput(processId: string, callback: OutputCallback, onGap?: () => void): () => void {
    if (!outputListeners.has(processId)) {
      outputListeners.set(processId, new Set());
    }
    outputListeners.get(processId)!.add(callback);

    // Replay whatever the process said before anyone was listening, in order, then discard
    // it — later subscribers join the live stream, exactly as they did before.
    const buffered = earlyOutput.get(processId);
    if (buffered) {
      earlyOutput.delete(processId);
      for (const chunk of buffered) {
        callback(chunk.bytes, chunk.seq);
        noteConsumed(processId, chunk.seq);
      }
    }
    if (earlyLoss.delete(processId)) onGap?.();

    return () => {
      const listeners = outputListeners.get(processId);
      if (!listeners) return;
      listeners.delete(callback);
      // An empty set per id used to stay for every process ever subscribed to.
      if (listeners.size === 0) {
        outputListeners.delete(processId);
        // Nobody is consuming: what was consumed says nothing about the next subscriber.
        consumedSeqs.delete(processId);
        abandonSeqWaiters(processId);
      }
    };
  }

  return {
    deliver,
    onOutput,
    whenRendered,
    /** An exited process's model is forgotten, and what it said with it. */
    forget(processId: string): void {
      earlyOutput.delete(processId);
      consumedSeqs.delete(processId);
    },
    /** It runs again under the same id: nothing kept of the old run is waited for or replayed. */
    startedAgain(processId: string): void {
      consumedSeqs.delete(processId);
      abandonSeqWaiters(processId);
      earlyOutput.delete(processId);
    },
    clear(): void {
      outputListeners.clear();
      earlyOutput.clear();
      earlyLoss.clear();
      for (const id of [...seqWaiters.keys()]) abandonSeqWaiters(id);
      consumedSeqs.clear();
    },
    counts: () => ({
      outputListeners: outputListeners.size,
      earlyOutput: earlyOutput.size,
      consumedSeqs: consumedSeqs.size,
      seqWaiters: seqWaiters.size
    })
  };
}
