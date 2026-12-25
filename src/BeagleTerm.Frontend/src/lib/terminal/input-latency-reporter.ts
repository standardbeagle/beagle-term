/**
 * The window's one input-latency probe (input-latency.ts), reporting to the GUI backend's debug log
 * as `diag:inputLatency` → `[InputLatency]` (PerfMessageHandler), with what the window was doing:
 * how many terminals were in each output-gate mode, how many bytes the hidden ones held, and the
 * main thread's long tasks (> 50 ms) since the last report — the difference between "the network
 * was slow" and "the page was busy".
 */
import { send } from '$lib/stores/messages';
import { createInputLatencyProbe, type InputLatencySummary } from './input-latency';
import type { OutputGate, OutputGateMode } from './output-gate';

const gates = new Set<OutputGate>();

/** A live terminal's gate, counted in the report's context while registered. Returns the release. */
export function registerOutputGate(gate: OutputGate): () => void {
  gates.add(gate);
  return () => { gates.delete(gate); };
}

let longTasks = 0;
let longTaskMs = 0;
let longTaskMaxMs = 0;

function observeLongTasks(): void {
  if (typeof PerformanceObserver === 'undefined') return;
  try {
    const observer = new PerformanceObserver((list) => {
      for (const entry of list.getEntries()) {
        longTasks++;
        longTaskMs += entry.duration;
        if (entry.duration > longTaskMaxMs) longTaskMaxMs = entry.duration;
      }
    });
    observer.observe({ type: 'longtask', buffered: false });
  } catch {
    // Not supported here (non-Chromium dev browser): the report just goes without it.
  }
}
observeLongTasks();

function report(summary: InputLatencySummary): void {
  const modes: Record<OutputGateMode, number> = { live: 0, visible: 0, hidden: 0, resting: 0 };
  let heldBytes = 0;
  let lost = 0;
  for (const g of gates) {
    modes[g.mode]++;
    heldBytes += g.held;
    if (g.lost) lost++;
  }
  send('diag:inputLatency', {
    ...summary,
    terminals: modes,
    heldBytes,
    lostTerminals: lost,
    longTasks,
    longTaskMs: Math.round(longTaskMs),
    longTaskMaxMs: Math.round(longTaskMaxMs)
  });
  longTasks = 0;
  longTaskMs = 0;
  longTaskMaxMs = 0;
}

export const inputLatency = createInputLatencyProbe({
  now: () => performance.now(),
  report
});
