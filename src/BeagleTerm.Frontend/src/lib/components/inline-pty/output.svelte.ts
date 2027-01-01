/** The way of the program's output to the emulator: held back while nobody sees it, acknowledged once it is parsed. */
import { untrack } from 'svelte';
import { perfEnabled, perfOutputReceived, perfEchoPainted } from '$lib/perf/perf';
import { pageVisibility } from '$lib/stores/page-visibility.svelte';
import { processStore } from '$lib/stores/process.svelte';
import { hasTerminalBox } from '$lib/terminal/first-box';
import { createGpuVisibility, type GpuVisibility } from '$lib/terminal/gpu-renderer';
import { isUserTyping } from '$lib/terminal/input-activity';
import { inputLatency, registerOutputGate } from '$lib/terminal/input-latency-reporter';
import { createOutputFlow, type OutputFlow } from '$lib/terminal/output-flow';
import { createOutputGate, type OutputGate, type OutputGateMode } from '$lib/terminal/output-gate';
import { questionAnswersOf } from '$lib/terminal/question-answers';
import { writesRepaintsAtTheirSize } from '$lib/terminal/repaint-size';
import type { PtyInstance } from '$lib/utils/pty-setup';
import { nextMaxCursorY } from '$lib/utils/pty-shrink';
import type { PtyBlock } from './block.svelte';
import type { Waits } from './waits.svelte';
import type { LiveFit } from './live-fit.svelte';

export function createOutput(block: PtyBlock, waits: Waits, fit: LiveFit) {
  /**
   * A live terminal holds its WebGL context only while it can be seen (gpu-renderer.ts). It watches
   * its own container, not the block: the terminal moves (dock, fullscreen) and a background desktop
   * or a parked slot has no box at all — both are "not on screen" here.
   */
  /**
   * Flow-control acks for a live stream (terminal/output-flow.ts): created when this block knows
   * its process id, ended on exit and on teardown — a terminal that goes away must tell the daemon
   * to stop counting, or a program it was holding waits out the daemon's stall limit first.
   */
  let outputFlow: OutputFlow | null = null;
  /**
   * How fast output reaches xterm, by whether anyone can see this terminal (terminal/output-gate.ts):
   * at once while it has the keyboard, coalesced while it is merely on screen, held and batched
   * (or dropped and resynced from the daemon's screen) while it is not. Keeps terminals nobody is
   * looking at off the main thread the keystroke and its echo need.
   */
  let outputGate: OutputGate | null = null;
  let releaseGate: (() => void) | null = null;
  /** The container intersects the viewport and has a box (the GPU observer's verdict). */
  let onScreen = true;
  let gpuObserver: IntersectionObserver | null = null;
  /** Re-measures the DOM renderer when the terminal gets a box back (`pty.remeasure`). */
  let boxObserver: ResizeObserver | null = null;
  let gpuVisibility: GpuVisibility | null = null;
  /** When output last arrived: an exit is reported once it has been quiet (program-exit.ts). */
  let lastOutputAt = 0;
  let unsubPageVisibility: (() => void) | null = null;
  let questionAnswers: ReturnType<typeof questionAnswersOf>;
  let writeRepaint: ReturnType<typeof writesRepaintsAtTheirSize> | null = null;

  function watchGpuVisibility() {
    if (!block.pty || !block.containerRef || block.destroyed || typeof IntersectionObserver === 'undefined') return;
    gpuVisibility = createGpuVisibility(block.pty.gpuRenderer);
    gpuObserver = new IntersectionObserver((entries) => {
      if (block.destroyed || !gpuVisibility) return;
      const entry = entries[entries.length - 1];
      const r = entry.boundingClientRect;
      onScreen = entry.isIntersecting && r.width > 0 && r.height > 0;
      gpuVisibility.setVisible(onScreen);
      updateGateMode();
    }, { threshold: 0 });
    gpuObserver.observe(block.containerRef);

    // The IntersectionObserver above answers after the first visible frame has painted, and a DOM
    // renderer built while this terminal had no box paints that frame double-spaced. A
    // ResizeObserver answers after layout and before paint, so the spacing is right in frame one.
    if (typeof ResizeObserver === 'undefined') return;
    let hadNoBox = false;
    boxObserver = new ResizeObserver((entries) => {
      if (block.destroyed) return;
      const r = entries[entries.length - 1].contentRect;
      const noBox = r.width === 0 || r.height === 0;
      if (hadNoBox && !noBox) {
        takeGpuForBox();
        block.pty?.remeasure();
      }
      hadNoBox = noBox;
    });
    boxObserver.observe(block.containerRef);
  }

  /**
   * Given a box again, the terminal takes WebGL back before anything measures it: WebGL's cells are whole pixels and
   * the DOM renderer's are not, so a size measured first was corrected in a later frame. Whether it is really in view
   * (it may be scrolled out) the IntersectionObserver is asked again: it reports only a change.
   */
  function takeGpuForBox() {
    if (!gpuVisibility || !gpuObserver || !block.containerRef || !hasTerminalBox(block.containerRef)) return;
    gpuVisibility.setVisible(true);
    gpuObserver.unobserve(block.containerRef);
    gpuObserver.observe(block.containerRef);
  }

  function gateMode(): OutputGateMode {
    if (!onScreen) return 'hidden';
    if (!pageVisibility.isVisible()) return pageVisibility.onlyLocked() ? 'resting' : 'hidden';
    return block.focused ? 'live' : 'visible';
  }

  function updateGateMode() {
    outputGate?.setMode(gateMode());
  }

  // Focus moves the gate between live and visible.
  $effect(() => {
    void block.focused;
    untrack(updateGateMode);
  });

  /*
   * A path is pasted, and a terminal attached or reset knows only from the daemon's paint that its program takes pastes: before
   * that, the path would arrive as typed keys. The first output after the last ask is that paint. A new program that draws
   * nothing gets the path when the wait for its first drawing is over.
   */
  let paintsAsked = 0;
  let modesKnown = $state(true);
  function awaitModes(): void {
    paintsAsked++;
    modesKnown = false;
  }

  /** Opens the way for a terminal just made; `resync` gets the daemon's screen for what was dropped. Returns what names its own replies. */
  function open(pty: PtyInstance, resync: () => void) {
    /** Names the terminal's own replies, so that with several windows open the program gets each one once. */
    questionAnswers = questionAnswersOf(pty.terminal);
    writeRepaint = writesRepaintsAtTheirSize(pty.terminal);
    outputGate = createOutputGate({
      write: (chunks) => { for (const c of chunks) writeOutputData(c.data, c.seq); },
      // Dropped unparsed: acknowledged at once, so the daemon never stalls a hidden program.
      discard: (bytes) => flowFor(block.processId)?.parsed(bytes),
      resync,
      isTyping: () => isUserTyping()
    });
    releaseGate = registerOutputGate(outputGate);
    unsubPageVisibility = pageVisibility.subscribe(() => updateGateMode());
    updateGateMode();
    return questionAnswers;
  }

  /** Every chunk of this terminal's output enters here, and the gate decides when xterm sees it. */
  function receiveOutput(data: Uint8Array, seq?: number) {
    if (outputGate) outputGate.push(data, seq);
    else writeOutputData(data, seq);
  }

  /** This stream's flow-control acks, made on first use once the process id is known. */
  function flowFor(id: string | null): OutputFlow | null {
    if (!id || block.exited || block.destroyed) return null;
    if (!outputFlow) {
      outputFlow = createOutputFlow(
        (bytes) => processStore.ackOutput(id, { bytes }, block.routeManager(id)),
        () => processStore.ackOutput(id, { stop: true }, block.routeManager(id))
      );
    }
    return outputFlow;
  }

  /**
   * A line of our own on a block that stays live (typed-ahead input it could not keep, output skipped while hidden).
   * It goes through the parse queue like output and grows the live fit the same way: written
   * bare, it landed below a block one row tall and showed cut off until the block was dragged
   * larger.
   */
  function writeNotice(line: string) {
    if (!block.pty) return;
    block.pendingWrites++;
    block.pty.terminal.writeln(line, () => {
      block.pendingWrites--;
      if (block.pty) block.maxCursorY = nextMaxCursorY(block.maxCursorY, block.pty.terminal.buffer.active);
      waits.notePainted();
      fit.scheduleGrowLiveFit();
    });
  }

  function writeOutputData(data: Uint8Array, seq?: number) {
    if (!block.pty) return;
    // Two distinct latencies: "echo" is bytes-arrived (what the backend can also see the
    // tail of), "paint" is xterm's write callback — the first moment the character is
    // actually on screen. The gap between them is frontend render cost.
    const arrivedAt = perfEnabled() ? performance.now() : 0;
    lastOutputAt = Date.now();
    const sid = block.processId ?? '';
    perfOutputReceived(sid);
    block.pendingWrites++;
    const flow = flowFor(block.processId);
    questionAnswers?.written(seq);
    const asked = paintsAsked;
    const parsed = () => {
      if (asked === paintsAsked) modesKnown = true;
      questionAnswers?.parsed();
      block.pendingWrites--;
      flow?.parsed(data.length);
      inputLatency.outputParsed(sid);
      if (perfEnabled()) perfEchoPainted(sid, arrivedAt);
      // A dock can take the terminal away while this was being written.
      if (!block.pty) return;
      block.maxCursorY = nextMaxCursorY(block.maxCursorY, block.pty.terminal.buffer.active);
      waits.notePainted();
      fit.scheduleGrowLiveFit();
    };
    // Output the program wrote has a number; a repaint has none (PtyOutputPump).
    if (seq === undefined) writeRepaint?.(data, parsed);
    else block.pty.terminal.write(data, parsed);
  }

  /** Ends the acknowledgements of this stream; the next output starts new ones. */
  function endFlow(tell?: boolean) {
    outputFlow?.end(tell);
    outputFlow = null;
  }

  /** Nothing streams into it any more: hand its WebGL context back for good (gpu-renderer.ts). */
  function retireGpu() {
    gpuObserver?.disconnect();
    gpuObserver = null;
    if (gpuVisibility) gpuVisibility.retire();
    else block.pty?.gpuRenderer.release();
  }

  function dispose() {
    gpuObserver?.disconnect();
    gpuObserver = null;
    boxObserver?.disconnect();
    boxObserver = null;
    gpuVisibility?.dispose();
    gpuVisibility = null;
    // What the gate still holds goes into the terminal before its screen is captured (the teardown of InlinePtyTerminal.svelte).
    outputGate?.flush();
    outputGate?.dispose();
    outputGate = null;
    releaseGate?.();
    releaseGate = null;
    unsubPageVisibility?.();
    outputFlow?.end();
    outputFlow = null;
  }

  return {
    get outputGate() { return outputGate; },
    get lastOutputAt() { return lastOutputAt; },
    get modesKnown() { return modesKnown; },
    open, watchGpuVisibility, takeGpuForBox, receiveOutput, writeNotice, endFlow, awaitModes, retireGpu, dispose
  };
}

export type Output = ReturnType<typeof createOutput>;
