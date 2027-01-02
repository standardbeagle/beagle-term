/** Walking the history with the keyboard: the block headers are the cursor's stops (KEYMAP.blocks). */
import { keybindingsStore } from '$lib/stores/keybindings.svelte';

export interface BlockKeysDeps {
  output(): HTMLElement | undefined;
  focusInput(): void;
  openMoveMenu(executionId: string): boolean;
}

export function createBlockKeys(deps: BlockKeysDeps) {
  // --- Keyboard navigation through the history blocks ---------------------------------------
  // Focus is the cursor (a DOM fact that is meaningless across a desktop switch, so it is not
  // kept in a store); each block's header is the focus target. See KEYMAP.blocks.

  let blockCursorActive = $state(false);

  function blockHeaders(): HTMLElement[] {
    const outputContainer = deps.output();
    return outputContainer
      ? Array.from(outputContainer.querySelectorAll<HTMLElement>('.exec-slot:not(.parked) [data-block-header]'))
      : [];
  }

  function focusBlockAt(headers: HTMLElement[], index: number) {
    const el = headers[Math.max(0, Math.min(headers.length - 1, index))];
    if (!el) return;
    // preventScroll: focus() would scroll every ancestor, sideways included; the block is brought
    // into view vertically, within its own scroller, by the line below.
    el.focus({ preventScroll: true });
    el.scrollIntoView({ block: 'nearest' });
  }

  /** Enter the history: the newest block that has something to say (else the last one). */
  function focusLastBlock(): boolean {
    const headers = blockHeaders();
    if (headers.length === 0) return false;
    focusBlockAt(headers, headers.length - 1);
    return true;
  }

  function clickInBlock(header: HTMLElement, selector: string) {
    header.querySelector<HTMLElement>(selector)?.click();
  }

  function handleBlockKeyDown(event: KeyboardEvent) {
    const header = event.target as HTMLElement;
    // Only while a header itself has focus: keys typed into a block's terminal or a table
    // inside it belong to that element.
    if (!header?.matches?.('[data-block-header]')) return;
    if (event.ctrlKey || event.metaKey || event.altKey) return;
    if (event.key === 'm') {
      const id = header.closest<HTMLElement>('.execution-block')?.dataset.executionId;
      if (id && deps.openMoveMenu(id)) { event.preventDefault(); event.stopPropagation(); return; }
    }

    const action = keybindingsStore.matchBlockAction(event);
    if (!action) return;
    event.preventDefault();
    event.stopPropagation();

    const headers = blockHeaders();
    const i = headers.indexOf(header);
    const liveIndexes = headers.flatMap((h, idx) => (h.hasAttribute('data-live') ? [idx] : []));

    switch (action) {
      case 'block:prev': focusBlockAt(headers, i - 1); break;
      case 'block:next':
        if (i >= headers.length - 1) deps.focusInput();
        else focusBlockAt(headers, i + 1);
        break;
      case 'block:first': focusBlockAt(headers, 0); break;
      case 'block:last': focusBlockAt(headers, headers.length - 1); break;
      case 'block:prev-live': {
        const t = [...liveIndexes].reverse().find((n) => n < i);
        if (t !== undefined) focusBlockAt(headers, t);
        break;
      }
      case 'block:next-live': {
        const t = liveIndexes.find((n) => n > i);
        if (t !== undefined) focusBlockAt(headers, t);
        break;
      }
      case 'block:toggle': clickInBlock(header, '.collapse-toggle'); break;
      case 'block:stop':
        clickInBlock(header, '[data-testid="execution-stop"], [data-testid="execution-clear"]');
        // A cleared block is gone from the list: on to the one that took its place, else the input.
        if (!header.isConnected) {
          const left = blockHeaders();
          if (left.length > 0) focusBlockAt(left, i);
          else deps.focusInput();
        }
        break;
      case 'block:dock': clickInBlock(header, '[data-testid="execution-dock"]'); break;
      case 'block:fullscreen': clickInBlock(header, '[data-action="fullscreen"]'); break;
      case 'block:exit': deps.focusInput(); break;
      case 'block:help': window.dispatchEvent(new CustomEvent('beagle:open-help')); break;
    }
  }

  return {
    /** A block's header has the keyboard. */
    get blockCursorActive() { return blockCursorActive; },
    set blockCursorActive(value: boolean) { blockCursorActive = value; },
    blockHeaders,
    focusLastBlock,
    handleBlockKeyDown
  };
}
