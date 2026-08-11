import { perfEnabled, perfMark } from '$lib/perf/perf';

export interface TerminalOutputBatcher {
  enqueue(data: Uint8Array): void;
  flush(): void;
  dispose(): void;
}

export function createTerminalOutputBatcher(
  write: (data: Uint8Array) => void,
  requestFrame: (callback: FrameRequestCallback) => number = requestAnimationFrame,
  cancelFrame: (handle: number) => void = cancelAnimationFrame
): TerminalOutputBatcher {
  let chunks: Uint8Array[] = [];
  let byteLength = 0;
  let frameId: number | null = null;
  let disposed = false;
  // Arrival time of the first chunk in the current batch. Coalescing to a frame trades
  // latency for throughput, and that trade is invisible at the call site — "pty.batch.delay"
  // makes it measurable. NOTE: in a backgrounded tab rAF never fires, so this delay grows
  // unbounded until something calls flush().
  let batchStartedAt = 0;

  function writeQueued(): void {
    frameId = null;
    if (disposed || byteLength === 0) return;
    if (perfEnabled()) perfMark('fe.pty.batchDelay', performance.now() - batchStartedAt);

    const output = new Uint8Array(byteLength);
    let offset = 0;
    for (const chunk of chunks) {
      output.set(chunk, offset);
      offset += chunk.byteLength;
    }
    chunks = [];
    byteLength = 0;
    write(output);
  }

  return {
    enqueue(data) {
      if (disposed || data.byteLength === 0) return;
      if (chunks.length === 0 && perfEnabled()) batchStartedAt = performance.now();
      chunks.push(data);
      byteLength += data.byteLength;
      frameId ??= requestFrame(writeQueued);
    },
    flush() {
      if (frameId !== null) {
        cancelFrame(frameId);
        frameId = null;
      }
      writeQueued();
    },
    dispose() {
      disposed = true;
      chunks = [];
      byteLength = 0;
      if (frameId !== null) cancelFrame(frameId);
      frameId = null;
    }
  };
}
