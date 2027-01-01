/** What the block says while its program is not on screen yet: starting, attaching, held for a slot, or its host silent. */
import { untrack } from 'svelte';
import { remoteLinks, remoteLinkText } from '$lib/stores/remote-links.svelte';
import { replaceFlows } from '$lib/stores/replace-flows.svelte';
import { slotWaitStore } from '$lib/stores/slot-waits.svelte';
import { hasDrawn } from '$lib/utils/pty-shrink';
import type { PtyBlock, BlockProps } from './block.svelte';

export function createWaits(block: PtyBlock, props: BlockProps) {
  /*
   * Until the program first draws, the block is one row of nothing — a thin outline that reads as
   * broken. Programs can legitimately take seconds to draw: opencode asks the terminal where its
   * cursor is (ESC[6n) several times and waits for each answer before it paints (~1.9s measured
   * with nobody answering), and a reattach waits on the daemon. So a block that has not drawn
   * after WAIT_SHOW_MS says what it is waiting for, animated, and the strip goes on first paint.
   * "Drawn" is text on screen or the alternate screen: opencode paints with coloured blanks.
   */
  const WAIT_SHOW_MS = 300;
  const WAIT_SLOW_MS = 4000;
  let painted = $state(false);
  let waitShown = $state(false);
  let waitSlow = $state(false);
  let waitPhase = $state<'starting' | 'attaching' | 'reattaching'>(
    untrack(() => (props.attachSessionId ? 'attaching' : 'starting')));
  let waitTimers: ReturnType<typeof setTimeout>[] = [];
  const waitLabel = $derived(
    waitPhase === 'starting'
      ? (waitSlow ? `Waiting for ${block.programName} to draw…` : `Starting ${block.programName}…`)
      : waitPhase === 'attaching'
        ? (waitSlow ? `Still attaching to ${block.programName}…` : `Attaching to ${block.programName}…`)
        : (waitSlow ? `Still reconnecting to ${block.programName}…` : `Reconnecting to ${block.programName}…`));

  function startWaiting(phase: typeof waitPhase): void {
    for (const t of waitTimers) clearTimeout(t);
    painted = false;
    waitShown = false;
    waitSlow = false;
    waitPhase = phase;
    waitTimers = [
      setTimeout(() => { waitShown = true; }, WAIT_SHOW_MS),
      setTimeout(() => { waitSlow = true; }, WAIT_SLOW_MS),
    ];
  }

  /** After a write has been parsed: has the program put anything on screen yet? */
  function notePainted(): void {
    if (painted || !block.pty) return;
    if (!hasDrawn(block.pty.terminal.buffer.active)) return;
    painted = true;
    for (const t of waitTimers) clearTimeout(t);
    waitTimers = [];
  }

  $effect(() => {
    if (props.completed) return;
    untrack(() => startWaiting(waitPhase));
    return () => { for (const t of waitTimers) clearTimeout(t); waitTimers = []; };
  });

  /** Set when the backend could not spawn this process at all (see process:error). */
  let spawnFailure = $state<string | null>(null);
  /** The waiting strip is up (see WAIT_SHOW_MS). */
  const waiting = $derived(waitShown && !painted && !block.exited && !props.completed && !spawnFailure);

  /*
   * An agent program waits for an agent slot in its host's tman queue before the daemon starts it
   * (docs/features/fleet-allocation.md). The wait is the spawn's, kept by its correlation id in
   * slotWaitStore (a remounted block adopts the same id), and ends with the spawn's answer: the
   * program starting, or the user's Cancel answered `slot-cancelled`. Shown in place of the
   * "Starting…" strip, in the shared activity vocabulary, with the one thing the user can do.
   */
  let slotCorrelationId = $state<string | null>(null);
  const slotWaiting = $derived(!block.exited && !props.completed && !spawnFailure && !!slotWaitStore.get(slotCorrelationId));
  /*
   * Its host's session server is being replaced once idle (Drain → Replace → Continue): the daemon starts no new work
   * while it drains, and the backend holds this spawn until the flow moves on. Same correlation id as the slot wait.
   */
  const drainHeld = $derived(!block.exited && !props.completed && !spawnFailure && !!replaceFlows.heldFor(slotCorrelationId));
  /** A terminal on another computer: that it does not answer, was lost, or lost output. */
  const linkNews = $derived.by(() => {
    const link = remoteLinks.of(block.processId ?? props.attachSessionId);
    const text = link && remoteLinkText(link, Date.now());
    return text ? { text, link: link.link } : null;
  });

  return {
    get painted() { return painted; },
    get waitSlow() { return waitSlow; },
    get waiting() { return waiting; },
    get waitLabel() { return waitLabel; },
    get slotWaiting() { return slotWaiting; },
    get drainHeld() { return drainHeld; },
    get linkNews() { return linkNews; },
    get spawnFailure() { return spawnFailure; },
    set spawnFailure(value: string | null) { spawnFailure = value; },
    get slotCorrelationId() { return slotCorrelationId; },
    set slotCorrelationId(value: string | null) { slotCorrelationId = value; },
    startWaiting, notePainted
  };
}

export type Waits = ReturnType<typeof createWaits>;
