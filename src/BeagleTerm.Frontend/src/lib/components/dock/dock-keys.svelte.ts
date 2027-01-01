import type { Desktop, DesktopProcess } from '$lib/types/desktop';
import { dockStore } from '$lib/stores/dock.svelte';
import { clearActionFor } from '$lib/stores/process-clear';
import type { WorkEntry } from '$lib/stores/work-items.svelte';
import { removeWork, stopWork } from '$lib/stores/work-actions';
import { keybindingsStore } from '$lib/stores/keybindings.svelte';
import { entrySelection, moveSelection, selectionAfterRemoval } from '$lib/utils/dock-nav';
import { tick, untrack } from 'svelte';

/** The dock's key context: which card the keyboard is on, and what its keys do there. */
export function createDockKeys(dock: {
  readonly desktop: Desktop;
  /** Every card, column by column. */
  readonly cardIds: string[];
  readonly dockedProcesses: readonly DesktopProcess[];
  readonly workNow: readonly WorkEntry[];
  readonly asideEl: HTMLElement | null;
  shutDown: (proc: DesktopProcess) => void;
  onLeave: () => void;
}) {
  /** The card the keyboard is on. Per view: a desktop switch starts again from the entry card. */
  let selectedId = $state<string | null>(null);
  /** The one card Tab lands on (roving tabindex). */
  const tabStop = $derived(
    selectedId && dock.cardIds.includes(selectedId) ? selectedId : entrySelection(dock.cardIds, dockStore.lastDockedFor(dock.desktop.id))
  );

  /** A card's own button (DockOpen): what the keyboard is on. */
  function cardButton(id: string): HTMLElement | null {
    return dock.asideEl?.querySelector<HTMLElement>(`.dock-card[data-process-id="${CSS.escape(id)}"] > .dock-open`) ?? null;
  }

  function focusCard(id: string) {
    selectedId = id;
    void tick().then(() => cardButton(id)?.focus());
  }

  // Ctrl+Shift+F (App focusDock → dockStore.requestFocus): put the keyboard on the asked card. A
  // request is acted on once, and only by the dock showing its desktop.
  let handledFocusSeq = 0;
  $effect(() => {
    const req = dockStore.focusRequest;
    if (!req || req.seq === handledFocusSeq || req.desktopId !== dock.desktop.id) return;
    handledFocusSeq = req.seq;
    untrack(() => focusCard(req.processId));
  });

  /** Delete on a card: what its × does — clear what is gone, else shut it down (asks first). */
  async function removeFromKeyboard(proc: DesktopProcess) {
    const after = selectionAfterRemoval(dock.cardIds, proc.id);
    const action = clearActionFor(dock.desktop.id, proc.id);
    if (action) action.run();
    else dock.shutDown(proc);
    await tick();
    if (dock.desktop.processes.some((p) => p.id === proc.id) && dockStore.isDocked(dock.desktop.id, proc.id)) {
      focusCard(proc.id); // declined, or still closing: stay on it
    } else if (after) {
      focusCard(after);
    } else {
      dock.onLeave();
    }
  }

  /** Delete on background work: stop it, or take a finished one off the list. The keyboard stays in the dock. */
  async function removeWorkFromKeyboard(entry: WorkEntry) {
    const after = selectionAfterRemoval(dock.cardIds, entry.item.id);
    if (entry.item.running) stopWork(entry);
    else removeWork(entry);
    await tick();
    if (dock.cardIds.includes(entry.item.id)) focusCard(entry.item.id);
    else if (after) focusCard(after);
    else dock.onLeave();
  }

  function onDockKey(e: KeyboardEvent) {
    if (e.defaultPrevented) return;
    const target = e.target as HTMLElement | null;
    if (!target?.classList?.contains('dock-open')) return; // a card's other buttons keep their keys
    const action = keybindingsStore.matchDockAction(e);
    const id = target.closest<HTMLElement>('.dock-card')?.dataset.processId ?? '';
    const proc = dock.dockedProcesses.find((p) => p.id === id);
    const entry = proc ? undefined : dock.workNow.find((w) => w.item.id === id);
    if (!action || !(proc || entry)) return;
    e.preventDefault();
    e.stopPropagation();
    switch (action) {
      case 'dock:undock': target.click(); break; // whatever a click on the card does
      case 'dock:shutdown': void (proc ? removeFromKeyboard(proc) : removeWorkFromKeyboard(entry!)); break;
      case 'dock:leave': dock.onLeave(); break;
      default: {
        const next = moveSelection(dock.cardIds, id, action);
        if (next) focusCard(next);
      }
    }
  }

  function onDockFocusIn(e: FocusEvent) {
    const target = e.target as HTMLElement | null;
    // A press lands on the card, since its button takes no pointer: the button gets the keyboard.
    if (target?.classList?.contains('dock-card')) {
      target.querySelector<HTMLElement>(':scope > .dock-open')?.focus({ preventScroll: true });
      return;
    }
    const id = target?.classList?.contains('dock-open') ? target.closest<HTMLElement>('.dock-card')?.dataset.processId : undefined;
    if (id) selectedId = id;
  }

  return {
    get tabStop() { return tabStop; },
    cardButton, onDockKey, onDockFocusIn
  };
}
