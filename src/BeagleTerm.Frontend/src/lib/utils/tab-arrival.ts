/**
 * Did the Tab key bring the focus to a command bar? A bar gives Tab a meaning of its own (the start page, completions), which
 * would make a trap of it for someone who walks through the window with that key: what comes after the bar could never be
 * reached. So a bar that Tab came to lets the next Tab go on; any other key, or the pointer, ends that.
 */
export interface TabArrival {
  arrived: boolean;
}

/** Svelte action: keeps `state.arrived` for `node`. */
export function tabArrival(node: HTMLElement, state: TabArrival): { destroy(): void } {
  let last = '';
  const onKey = (event: KeyboardEvent) => {
    last = event.key;
    if (event.key !== 'Tab' && event.key !== 'Shift') state.arrived = false;
  };
  const onPointer = () => {
    last = '';
    state.arrived = false;
  };
  const onFocus = () => { state.arrived = last === 'Tab'; };
  window.addEventListener('keydown', onKey, true);
  window.addEventListener('pointerdown', onPointer, true);
  node.addEventListener('focus', onFocus);
  return {
    destroy() {
      window.removeEventListener('keydown', onKey, true);
      window.removeEventListener('pointerdown', onPointer, true);
      node.removeEventListener('focus', onFocus);
    }
  };
}
