/** The agent detail view: which pane's newest terminal is an agent's, and whether it is stretched over the pane. */
import { tick } from 'svelte';
import { agentDetail } from '$lib/stores/agent-detail.svelte';
import { hasLivePty } from '$lib/stores/desktop-executions';
import { interruptions } from '$lib/stores/interruptions.svelte';
import { processActivity } from '$lib/stores/process-activity.svelte';
import { hiddenNeedingAttention } from '$lib/utils/hidden-attention';
import type { TerminalView } from './terminal-view.svelte';
import type { FullScreen } from './full-screen.svelte';

interface AgentBlock { executionId: string; daemonProcessId: string; stretched: boolean; hasEarlier: boolean; hasLater: boolean }

export function createAgentBlocks(term: TerminalView, screen: FullScreen, blockHeaders: () => HTMLElement[]) {
  // --- The agent detail view ---------------------------------------------------------------------
  // A pane whose newest live terminal is an agent (the daemon's `agent` on its activity: claude, agy,
  // codex, copilot, ...) shows that terminal stretched to every edge of what is left of the pane, under a
  // top carousel of what the agent posted for the user (AgentCarousel). The terminal is as tall as the pane's
  // scroller but stays IN the transcript: what ran before it is above it and what ran after is below, always
  // a scroll away (it used to be laid over the pane with scrolling off, so that output could not be reached).
  // It is the pane's default view, the
  // same for every host (the rule is the program, never the transport). Nothing else is rearranged: a
  // split keeps its boxes, Fullscreen still covers the whole view, and a terminal the user put back to the
  // standard size stays there (agent-detail.svelte.ts, kept by the desktop's daemon).
  //
  // At most one block per pane is full size: the newest live terminal, when it is an agent's. The other
  // terminals keep the standard size above it. It does not follow the focus: that would resize two programs
  // on every click between them.
  function agentBlockOf(pane: string): AgentBlock | null {
    const shown = term.renderedExecutions.filter((r) => r.pane === pane && !r.parked);
    const last = shown.findLast((r) => hasLivePty(r.execution));
    if (!last) return null;
    const owner = term.processById.get(last.processId);
    const daemonProcessId = term.liveSessionOf(last.execution.id) ?? (owner?.type === 'pty' ? owner.daemonProcessId : undefined);
    if (!daemonProcessId || !processActivity.get(daemonProcessId)?.agent) return null;
    return { executionId: last.execution.id, daemonProcessId, stretched: agentDetail.stretched(term.desktopId, daemonProcessId), hasEarlier: shown[0] !== last,
      hasLater: shown.at(-1) !== last };
  }
  /** Each pane's agent terminal, by pane (`main` when the desktop shows one process). */
  const agentBlocks = $derived.by(() => {
    const out = new Map<string, AgentBlock>();
    if (!term.desktopId) return out;
    for (const pane of term.splitActive ? term.paneIds : ['main']) {
      const b = agentBlockOf(pane);
      if (b) out.set(pane, b);
    }
    return out;
  });
  const agentBlockByExecution = $derived(new Map([...agentBlocks.values()].map((b) => [b.executionId, b])));
  /** The pane holds its agent terminal stretched (and Fullscreen is not covering everything instead). */
  const paneStretched = (pane: string) => {
    const b = agentBlocks.get(pane);
    return !!b && b.stretched && screen.fullscreenExecutionId === null;
  };
  function toggleStretch(executionId: string) {
    const b = agentBlockByExecution.get(executionId);
    if (!b || !term.desktopId) return;
    agentDetail.setStretched(term.desktopId, b.daemonProcessId, !b.stretched);
    screen.refit();
    // Stretched from part-way up the transcript: show all of it. The block is exactly one view tall.
    if (!b.stretched) tick().then(() => term.blockElement(executionId)?.scrollIntoView({ block: 'nearest' }));
  }

  /**
   * "Earlier output" on a terminal: a wheel or a finger over a terminal belongs to its program, so a
   * terminal that covers the pane needs a way up that is not a scroll over it. Goes up most of a view,
   * keeping the terminal's top edge in sight, and gives the keyboard to the block above: PageUp and the
   * arrows carry on from there.
   */
  function showEarlier(executionId: string) {
    const block = term.blockElement(executionId);
    const view = block?.closest<HTMLElement>('.pane, .output-container');
    if (!block || !view) return;
    const top = block.getBoundingClientRect().top - view.getBoundingClientRect().top;
    view.scrollTop += top - view.clientHeight * 0.85;
    const headers = blockHeaders().filter((h) => view.contains(h));
    const at = headers.findIndex((h) => block.contains(h));
    headers[at - 1]?.focus({ preventScroll: true });
  }
  // Blocks the full-screen terminal covers that need the user (hidden-attention.ts): its header
  // says so and leaves full screen, so a failed reattach is never hidden behind a docked terminal.
  const hiddenAttention = $derived(hiddenNeedingAttention(
    term.renderedExecutions, screen.fullscreenExecutionId, (sid) => !!interruptions.reasonFor(sid), term.liveSessionOf));

  return {
    get agentBlocks() { return agentBlocks; },
    get agentBlockByExecution() { return agentBlockByExecution; },
    get hiddenAttention() { return hiddenAttention; },
    paneStretched, toggleStretch, showEarlier
  };
}

export type AgentBlocks = ReturnType<typeof createAgentBlocks>;
