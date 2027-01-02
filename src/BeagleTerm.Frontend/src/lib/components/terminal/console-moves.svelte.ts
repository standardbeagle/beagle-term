/** Moving a running block out of the console and back (docs/features/cli.md, Decision 4): the menu, the record it leaves, and the drop targets. */
import { untrack } from 'svelte';
import { centerFocus } from '$lib/stores/center-focus.svelte';
import { wayTo, type MovedItem } from '$lib/stores/console-live-items';
import { consoleMoves, type MoveStub } from '$lib/stores/console-moves.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { dockStore } from '$lib/stores/dock.svelte';
import { peelTab, SIDE_PANEL, takeOutShown } from '$lib/stores/pane-tab-peel';
import { processDrag } from '$lib/stores/process-drag-live';
import { cleanLine } from '$lib/utils/live-shelf';
import { dropZoneAt } from '$lib/utils/pane-drop';
import type { BarTarget } from '../ConsoleDropBar.svelte';
import type { ContextMenuItem } from '../ContextMenu.svelte';
import type { TerminalView } from './terminal-view.svelte';
import type { ConsoleList } from './console-list.svelte';

export interface ConsoleMovesDeps {
  /** The inline terminal that has the keyboard. */
  focusedTerminal(): string | null;
}

export function createConsoleMoves(term: TerminalView, rows: ConsoleList, deps: ConsoleMovesDeps) {
  // What the console started that moved out of it and still runs, with where it is NOW: it may have moved again since the
  // record was made. One this window can place nowhere it should be has ended or come back: only running work is listed.
  const cliMoved = $derived.by((): MovedItem[] => {
    if (!term.cliInFront || !term.cliRow) return [];
    const out: MovedItem[] = [];
    for (const stub of consoleMoves.of(term.cliRow.id)) {
      const at = desktopStore.locateDaemonProcessPane(stub.daemonProcessId);
      if (at) {
        if (at.processId === term.cliRow.id) continue;
        const desktop = desktopStore.desktops.find((d) => d.id === at.desktopId);
        if (desktop?.processes.find((p) => p.id === at.processId)?.state === 'exited') continue;
        const here = at.desktopId === term.desktopId;
        out.push({ stub, here, place: !here ? { kind: 'desktop', desktopId: at.desktopId, desktopName: desktop?.name }
          : { kind: dockStore.isDocked(at.desktopId, at.processId) ? 'dock' : 'pane' } });
      } else if (stub.place.kind === 'desktop' && !desktopStore.desktops.some((d) => d.id === stub.place.desktopId)) {
        // Its desktop is not a tab here (detached, or another window's): where the record says, for as long as it runs.
        out.push({ stub, here: false, place: stub.place });
      }
    }
    return out;
  });

  // Move to (docs/features/cli.md, Decision 4): `m` on a focused block, Ctrl+Alt+M from anywhere. One menu with keys.
  let moveMenu = $state<{ executionId: string; x: number; y: number } | null>(null);
  const moveItems = $derived.by((): ContextMenuItem[] => {
    const m = moveMenu;
    if (!m || !term.desktopId) return [];
    const id = m.executionId;
    const others = desktopStore.desktops.filter((d) => d.id !== term.desktopId);
    return [
      { label: 'New pane right (r)', testId: 'move-pane-right', action: () => { const pid = liftBlock(id); if (pid) tileBeside(pid, 'h'); } },
      { label: 'New pane below (b)', testId: 'move-pane-below', action: () => { const pid = liftBlock(id); if (pid) tileBeside(pid, 'v'); } },
      { label: 'Dock (d)', testId: 'move-dock', action: () => dockBlock(id) },
      ...others.slice(0, 9).map((d, i) => ({ label: `Desktop "${d.name}" (${i + 1})`, testId: 'move-desktop', action: () => moveBlock(id, d.id) })),
      { label: 'New desktop (n)', testId: 'move-new-desktop', action: () => moveBlock(id, desktopStore.createDesktop()) }
    ];
  });
  function onMoveMenuKey(e: KeyboardEvent) {
    if (!moveMenu) return;
    const keys: Record<string, string> = { r: 'move-pane-right', b: 'move-pane-below', d: 'move-dock', n: 'move-new-desktop' };
    let item = keys[e.key] ? moveItems.find((x) => x.testId === keys[e.key]) : undefined;
    if (!item && /^[1-9]$/.test(e.key)) item = moveItems.filter((x) => x.testId === 'move-desktop')[Number(e.key) - 1];
    if (!item) return;
    e.preventDefault();
    e.stopPropagation();
    moveMenu = null;
    item.action();
  }
  $effect(() => {
    if (!moveMenu) return;
    window.addEventListener('keydown', onMoveMenuKey, true);
    return () => window.removeEventListener('keydown', onMoveMenuKey, true);
  });
  /** Ctrl+Alt+M: the move menu for the focused inline terminal, else the CLI's newest live one. */
  function openMoveMenu(executionId?: string): boolean {
    if (!term.cliInFront) return false;
    const id = executionId ?? deps.focusedTerminal() ?? [...rows.cliLive].reverse().find((e) => term.liveSessionOf(e.id))?.id;
    if (!id || !term.liveSessionOf(id)) return false;
    const el = term.outputContainer?.querySelector(`[data-execution-id="${CSS.escape(id)}"]`)?.getBoundingClientRect();
    moveMenu = { executionId: id, x: el?.left ?? 100, y: (el?.top ?? 100) + 24 };
    return true;
  }

  /**
   * What a move out of the CLI leaves behind (docs/features/cli.md, Decision 4): its record, which keeps it in the
   * console's live list while it runs, and Undo for 10 s. Nothing in the output. Captured BEFORE the move, which takes the block out of the list.
   */
  function stubFor(executionId: string, place: MoveStub['place']): MoveStub | null {
    const cliRow = term.cliRow;
    if (!term.cliInFront || !cliRow) return null;
    const row = term.renderedExecutions.find((r) => r.execution.id === executionId && r.processId === cliRow.id);
    const daemonProcessId = term.liveSessionOf(executionId);
    if (!row || !daemonProcessId) return null;
    return {
      daemonProcessId, consoleId: cliRow.id, executionId, name: cleanLine(row.execution.command, 40) || 'terminal',
      ...(row.execution.hostKey ? { hostKey: row.execution.hostKey } : {}),
      ...(row.execution.consoleSeq ? { seq: row.execution.consoleSeq } : {}),
      place
    };
  }
  function bringBack(stub: MoveStub): void {
    const at = desktopStore.locateDaemonProcessPane(stub.daemonProcessId);
    if (!at || !term.desktopId || at.desktopId !== term.desktopId || at.processId === term.cliRow?.id) {
      desktopStore.addSystemError('bring back', 'Bring back works while the terminal is on this desktop. Show it, then move it here first.');
      return;
    }
    const outcome = desktopStore.mergeTerminal(term.desktopId, at.processId);
    if (outcome.ok) consoleMoves.forget(stub.daemonProcessId);
    else desktopStore.addSystemError('bring back', outcome.reason);
  }
  // Its desktop was closed and is opening again: the terminal comes to the front once it is there, unless the user has
  // gone to another desktop by then.
  let showWhenOpen = $state<string | null>(null);
  $effect(() => {
    const at = showWhenOpen ? desktopStore.locateDaemonProcessPane(showWhenOpen) : undefined;
    if (!at) return;
    showWhenOpen = null;
    if (untrack(() => desktopStore.activeDesktopId) === at.desktopId) desktopStore.goToTerminal(at.desktopId, at.processId);
  });
  function showMoved(target: { daemonProcessId?: string; executionId?: string }): void {
    showWhenOpen = null;
    if (target.executionId) {
      if (term.desktopId) desktopStore.setActiveDesktop(term.desktopId); // the user stays here: a desktop still reopening does not come forward
      // As the shelf's jump did: the block comes into view and its header takes the keyboard (block keys, then on).
      const block = term.outputContainer?.querySelector<HTMLElement>(`[data-execution-id="${CSS.escape(target.executionId)}"]`);
      block?.scrollIntoView({ block: 'nearest' });
      block?.querySelector<HTMLElement>('[data-block-header]')?.focus({ preventScroll: true });
      return;
    }
    const id = target.daemonProcessId;
    if (!id) return;
    const way = wayTo(desktopStore.locateDaemonProcessPane(id), cliMoved.find((m) => m.stub.daemonProcessId === id)?.place, desktopStore.detachedDesktops);
    if (way.to === 'pane') {
      desktopStore.goToTerminal(way.desktopId, way.processId);
    } else if (way.to === 'reopen') {
      showWhenOpen = id;
      desktopStore.reattachDesktop(way.desktopId);
    } else {
      desktopStore.addSystemError('go to', `It is on ${way.name}, which is not open in this window.`);
    }
  }
  /** Docks a console's block and records the move: by Dock and by its × alike, it stays in the console's live list. */
  function dockRecorded(executionId: string) {
    const stub = stubFor(executionId, { kind: 'dock' });
    const outcome = desktopStore.dockTerminal(executionId);
    if (outcome.ok && stub) consoleMoves.record(stub, () => bringBack(stub));
    return outcome;
  }
  function dockBlock(executionId: string) {
    const outcome = dockRecorded(executionId);
    if (!outcome.ok) desktopStore.addSystemError('dock', outcome.reason);
  }
  function moveBlock(executionId: string, toDesktopId: string) {
    const name = desktopStore.desktops.find((d) => d.id === toDesktopId)?.name;
    const stub = stubFor(executionId, { kind: 'desktop', desktopId: toDesktopId, ...(name ? { desktopName: name } : {}) });
    const outcome = desktopStore.moveTerminal(executionId, toDesktopId);
    if (!outcome.ok) desktopStore.addSystemError('move', outcome.reason);
    else if (stub) consoleMoves.record(stub, () => bringBack(stub));
  }
  /** A block carried by its grip becomes a tile at the release; the drop places it. */
  function liftBlock(executionId: string): string | null {
    const stub = stubFor(executionId, { kind: 'pane' });
    const outcome = desktopStore.liftTerminal(executionId);
    if (outcome.ok) {
      if (stub) consoleMoves.record(stub, () => bringBack(stub));
      return outcome.processId;
    }
    desktopStore.addSystemError('move', outcome.reason);
    return null;
  }
  /**
   * A terminal placed beside the console: a real split of the console's pane, to its right (`h`) or under it (`v`)
   * — desktop-panes `movePane`, tmux join-pane. Where the console cannot be split (no CLI row), the ordinary tiling.
   */
  function tileBeside(processId: string, dir: 'h' | 'v'): void {
    if (!term.desktopId) return;
    if (term.cliRow && term.cliRow.id !== processId && desktopStore.dropProcessOnPane(term.desktopId, processId, term.desktopId, term.cliRow.id, { dir })) return;
    desktopStore.tileProcess(term.desktopId, processId);
  }

  // ── Drag drop zones (docs/features/cli.md, Decision 4) ──────────────────────
  // While something is carried out of this console (a terminal block by its grip) or a tile of this desktop is
  // dragged, the four big targets appear (ConsoleDropBar), and the console's list takes back a tile it started
  // (the ghost says `back into this console`) — and says why it refuses any other.
  const STAND_IN = 'block:';
  const dragHere = $derived.by(() => {
    const d = processDrag.current;
    if (!d || !term.desktopId || !term.cliRow || d.desktopId !== term.desktopId || d.processId === term.cliRow.id) return null;
    // The console is on screen: in front, or one of the panes of a split.
    if (!term.cliInFront && !(term.splitActive && term.paneIds.includes(term.cliRow.id))) return null;
    return d;
  });
  /** The block carried out of this console's list, while it is still inline. */
  const liftingExecution = $derived(dragHere?.processId.startsWith(STAND_IN) ? dragHere.processId.slice(STAND_IN.length) : null);
  /** Where the console is on screen, for the bar on its edge (read when the drag starts). */
  let consoleRect = $state<{ left: number; top: number; width: number; height: number } | null>(null);
  $effect(() => {
    if (!dragHere) { consoleRect = null; return; }
    if (consoleRect) return;
    const el = consoleBoxEl();
    const r = el?.getBoundingClientRect();
    consoleRect = r ? { left: r.left, top: r.top, width: r.width, height: r.height } : null;
  });
  /** The console's box on screen: its whole pane in a split (header included; a pane that is not focused is short), else the list. */
  function consoleBoxEl(): HTMLElement | undefined {
    if (term.splitActive && term.cliRow) return term.paneEls[term.cliRow.id]?.closest<HTMLElement>('[data-testid="layout-pane"]') ?? term.paneEls[term.cliRow.id];
    return term.outputContainer;
  }
  const barApplies = (d: { desktopId: string; processId: string }) => !!term.cliRow && d.processId !== term.cliRow.id
    && (!d.processId.startsWith(STAND_IN) || term.renderedExecutions.some((r) => r.execution.id === d.processId.slice(STAND_IN.length)));
  function dropOnBar(target: BarTarget, carried: string): boolean {
    // The window's side panel is a process only once it is let go somewhere.
    const processId = carried === SIDE_PANEL ? takeOutShown() : carried;
    if (!term.desktopId || !processId) return false;
    // A pane's tab carried out (PaneTabs): the panel becomes a panel process at the target.
    if (processId.startsWith('tab:')) {
      const [host, key] = processId.slice('tab:'.length).split('\u001f');
      return !!(host && key && peelTab(term.desktopId, host, key, target));
    }
    if (processId.startsWith(STAND_IN)) {
      const executionId = processId.slice(STAND_IN.length);
      if (target === 'dock') { dockBlock(executionId); return true; }
      if (target === 'new-desktop') { moveBlock(executionId, desktopStore.createDesktop()); return true; }
      const pid = liftBlock(executionId);
      if (!pid) return false;
      tileBeside(pid, target === 'pane-below' ? 'v' : 'h');
      return true;
    }
    if (target === 'dock') { desktopStore.dockProcess(term.desktopId, processId); return true; }
    if (target === 'new-desktop') return desktopStore.moveProcess(processId, desktopStore.createDesktop());
    tileBeside(processId, target === 'pane-below' ? 'v' : 'h');
    return true;
  }
  /** The live stub a tile left in this console, if it is one this console started. */
  function stubOfTile(processId: string): MoveStub | undefined {
    return (term.cliRow ? consoleMoves.of(term.cliRow.id) : []).find((st) => desktopStore.locateDaemonProcessPane(st.daemonProcessId)?.processId === processId);
  }
  const REFUSE_BACK = 'Started by another shell: it can go to a pane, the dock or a desktop';
  $effect(() => {
    if (!dragHere || !term.desktopId) return;
    const id = term.desktopId;
    return processDrag.registerZone({
      id: 'console-list',
      priority: 1,
      result: 'console',
      // The list's middle: its edge bands stay the pane drop's (split the console's pane on that side).
      contains: (x, y) => {
        const el = consoleBoxEl();
        const r = el?.getBoundingClientRect();
        return !!r && dropZoneAt({ left: r.left, top: r.top, width: r.width, height: r.height }, x, y) === 'center';
      },
      // A block still inline is not coming back: over its own list a release is a cancel (its slot says so). In a
      // split, a tile this console did not start keeps the middle's swap; only the console alone says why it refuses.
      applies: (d) => d.desktopId === id && !d.processId.startsWith(STAND_IN) && d.processId !== term.cliRow?.id
        && (!term.splitActive || !!stubOfTile(d.processId)),
      refusal: (d) => (stubOfTile(d.processId) ? null : REFUSE_BACK),
      drop: (_d, processId) => {
        const stub = stubOfTile(processId);
        if (!stub) return false;
        bringBack(stub);
        return true;
      }
    });
  });
  const backOffer = $derived(dragHere?.zone?.id === 'console-list' ? dragHere.zone : null);
  const backStub = $derived(backOffer && !backOffer.refused && dragHere ? stubOfTile(dragHere.processId) : undefined);

  function mergeTile(processId: string) {
    if (!term.desktopId) return;
    const outcome = desktopStore.mergeTerminal(term.desktopId, processId);
    if (outcome.ok) centerFocus.giveToAttach(term.desktopId, outcome.daemonProcessId);
    else desktopStore.addSystemError('merge', outcome.reason);
  }

  return {
    get cliMoved() { return cliMoved; },
    get moveItems() { return moveItems; },
    get dragHere() { return dragHere; },
    get liftingExecution() { return liftingExecution; },
    get consoleRect() { return consoleRect; },
    get backOffer() { return backOffer; },
    get backStub() { return backStub; },
    get moveMenu() { return moveMenu; },
    set moveMenu(value: { executionId: string; x: number; y: number } | null) { moveMenu = value; },
    openMoveMenu, showMoved, bringBack, dockRecorded, dockBlock, moveBlock, liftBlock, barApplies, dropOnBar, mergeTile
  };
}
