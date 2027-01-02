/** The console's list (docs/features/cli.md, Decision 2): which rows show, how large each card is, and the anchor at the top. */
import { untrack } from 'svelte';
import { consoleDispatch } from '$lib/stores/console-dispatch.svelte';
import { consoleUi } from '$lib/stores/console-ui.svelte';
import { consoleStore } from '$lib/stores/console.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { processActivity } from '$lib/stores/process-activity.svelte';
import { ptyRouteFor } from '$lib/stores/pty-route';
import { settingsStore } from '$lib/stores/settings.svelte';
import type { Execution } from '$lib/types';
import { cardSizes, focusCeilingPx } from '$lib/utils/console-cards';
import { planList } from '$lib/utils/console-list';
import { SvelteSet } from 'svelte/reactivity';
import type { TerminalView } from './terminal-view.svelte';

export function createConsoleList(term: TerminalView) {
  // The CLI's list (docs/features/cli.md, Decision 2): when the desktop's CLI is in front, its rows are one feed
  // across its machines in the daemon's order, finished rows fold away, and with the entry at the top the list is
  // mirrored (newest first, anchored at the top).
  const listAtTop = $derived(term.cliInFront && settingsStore.inputPosition === 'top');
  const cliMachinesShown = $derived(term.cliInFront ? consoleStore.machinesOf(term.cliRow) : []);
  const userOpenedRows = new SvelteSet<string>();
  let earlierOpen = $state(false);
  // `All │ Live`: Live hides finished rows and the fold, so the list becomes the running list.
  let liveOnly = $state(false);
  const cliLive = $derived(term.cliInFront ? term.renderedExecutions.filter((r) => !r.parked && !r.execution.endTime).map((r) => r.execution) : []);
  // The console's own rows: a program in the pane beside it is not a newer command of this list, and folded its results.
  const cliPlan = $derived(term.cliInFront
    ? planList(term.renderedExecutions.filter((r) => !r.parked && r.processId === term.foregroundId && (!liveOnly || !r.execution.endTime)), {
        userOpened: userOpenedRows,
        entryAtTop: listAtTop,
        earlierOpen,
        machineOf: (e) => e.hostKey ?? cliMachinesShown.find((m) => m.home)?.hostKey
      })
    : null);
  const cliRowsShown = $derived(cliPlan
    ? [...cliPlan.rows, ...term.renderedExecutions.filter((r) => r.parked)]
    : term.renderedExecutions);
  function machineLabelFor(execution: Execution): string | null {
    if (!cliPlan?.machineColumn) return null;
    const key = execution.hostKey ?? cliMachinesShown.find((m) => m.home)?.hostKey;
    return cliMachinesShown.find((m) => m.hostKey === key)?.label ?? key ?? null;
  }
  const waitingRows = $derived(term.cliInFront && term.cliRow ? consoleUi.waitingOf(term.cliRow.id) : []);

  // Card sizes (docs/features/cli.md, Decision 2): the only live item fills, the focused card is 60 % of the list's
  // view, the other cards a 3-line glance. Each is a window onto a terminal that keeps its rows (InlinePtyTerminal
  // `cardSize`), so focusing another card never resizes a running program.
  let listViewHeight = $state(0);
  /** The card the user last focused; it stays the focused size until another card is focused. */
  let lastFocusedCard = $state<string | null>(null);
  /** Cards the user sized (dragged their edge, or `⋯ → Fill the console`): left at that size. */
  const userSizedCards = new SvelteSet<string>();
  const cliCards = $derived(term.cliInFront && !term.splitActive
    ? cliLive.filter((e) => e.outputs.some((o) => o.type === 'pty') && !!desktopStore.getLiveInlinePtySession(e.id))
    : []);
  // A terminal just started comes in front: the focus the user gave an older card does not hold the new one back.
  let newestCard: string | null = null;
  $effect(() => {
    const newest = cliCards.length > 0 ? cliCards[cliCards.length - 1].id : null;
    if (newest && newest !== newestCard && newestCard !== null) lastFocusedCard = null;
    newestCard = newest;
  });
  const cardSizeMap = $derived(cardSizes(
    cliCards.map((e) => ({ id: e.id, needsYou: processActivity.get(term.liveSessionOf(e.id))?.state === 'needs-input' })),
    cliLive.length, lastFocusedCard, userSizedCards));
  function cardSizeOf(executionId: string): { size: 'focus' | 'glance'; focusPx: number } | null {
    const size = cardSizeMap.get(executionId);
    return size === 'focus' || size === 'glance' ? { size, focusPx: focusCeilingPx(listViewHeight) } : null;
  }

  // The CLI's daemon-held rows come back into this window once (a reload, a second window): waiting rows run when
  // their machine is up, old ones ask, and the move stubs return (console-dispatch.svelte.ts).
  $effect(() => {
    const c = term.cliRow;
    if (!c || !term.desktopId || !consoleStore.settingsOf(c.id)) return;
    const d = term.desktopId;
    untrack(() => void consoleDispatch.resume(c, d, (target, command, bash) =>
      desktopStore.executeOn(target, command, bash, undefined, ptyRouteFor(command, target))));
  });
  $effect(() => consoleDispatch.trackExits());
  // Entry at the top: while the reader is at the top, the list stays anchored there through every height change
  // (a new row, a streaming tail, Show all, an auto-collapse); scrolled away, the browser's scroll anchoring keeps
  // their place. Only with the CLI in front (docs/features/cli.md, Decision 5).
  $effect(() => {
    const el = term.outputContainer;
    if (!listAtTop || !el || typeof ResizeObserver !== 'function') return;
    let atTop = el.scrollTop <= 2;
    const onScroll = () => { atTop = el.scrollTop <= 2; };
    const ro = new ResizeObserver(() => { if (atTop) el.scrollTop = 0; });
    for (const child of Array.from(el.children)) ro.observe(child);
    const mo = new MutationObserver(() => { for (const child of Array.from(el.children)) ro.observe(child); if (atTop) el.scrollTop = 0; });
    mo.observe(el, { childList: true });
    el.addEventListener('scroll', onScroll, { passive: true });
    return () => { ro.disconnect(); mo.disconnect(); el.removeEventListener('scroll', onScroll); };
  });
  $effect(() => {
    // Entry at the top: the newest row is at the top, so the view starts there (and the browser's scroll anchoring
    // keeps a scrolled-away reader's place as rows are inserted above).
    if (listAtTop && term.outputContainer) term.outputContainer.scrollTop = 0;
  });

  return {
    get listAtTop() { return listAtTop; },
    get cliMachinesShown() { return cliMachinesShown; },
    get cliLive() { return cliLive; },
    get cliPlan() { return cliPlan; },
    get cliRowsShown() { return cliRowsShown; },
    get waitingRows() { return waitingRows; },
    get earlierOpen() { return earlierOpen; },
    set earlierOpen(value: boolean) { earlierOpen = value; },
    get liveOnly() { return liveOnly; },
    set liveOnly(value: boolean) { liveOnly = value; },
    get listViewHeight() { return listViewHeight; },
    set listViewHeight(value: number) { listViewHeight = value; },
    get lastFocusedCard() { return lastFocusedCard; },
    set lastFocusedCard(value: string | null) { lastFocusedCard = value; },
    userOpenedRows, userSizedCards, machineLabelFor, cardSizeOf
  };
}

export type ConsoleList = ReturnType<typeof createConsoleList>;
