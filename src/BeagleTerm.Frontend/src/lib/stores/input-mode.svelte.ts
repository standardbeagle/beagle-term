/**
 * Touch or pointer: by the LAST input, never the hardware. A Windows tablet reports a touch screen with a trackpad or
 * pen attached, so a media query cannot tell which the user is using now. A touch press switches the window to touch
 * mode; a mouse or pen press switches it back (each once the press has ended, so the tap lands where it was aimed). Written to `<html data-input-mode>`, which the header
 * styles read (bigger hit areas, controls always drawn), and readable here for components that change behaviour.
 */
export type InputMode = 'pointer' | 'touch';

let mode = $state<InputMode>('pointer');

/** The mode a `pointerdown` of `pointerType` puts the window in. */
export function modeFor(pointerType: string, current: InputMode): InputMode {
  if (pointerType === 'touch') return 'touch';
  if (pointerType === 'mouse' || pointerType === 'pen') return 'pointer';
  return current;
}

function apply(next: InputMode) {
  if (next === mode) return;
  mode = next;
  if (typeof document !== 'undefined') document.documentElement.dataset.inputMode = next;
}

export const inputMode = {
  get current(): InputMode { return mode; },
  get touch(): boolean { return mode === 'touch'; },
  /** Test hook, and the listener's body. */
  note(pointerType: string) { apply(modeFor(pointerType, mode)); }
};

/** Starts listening (once, for the page's life). Returns the teardown. */
export function startInputMode(): () => void {
  if (typeof window === 'undefined') return () => {};
  document.documentElement.dataset.inputMode = mode;
  // Applied once the press is over, never under it: touch mode enlarges the header controls, and a layout that moved
  // between a finger's down and its up sent the first tap after a switch to whatever slid under it.
  let timer: ReturnType<typeof setTimeout> | undefined;
  const onUp = (e: PointerEvent) => {
    const type = e.pointerType;
    clearTimeout(timer);
    timer = setTimeout(() => inputMode.note(type), 0);
  };
  window.addEventListener('pointerup', onUp, { capture: true, passive: true });
  window.addEventListener('pointercancel', onUp, { capture: true, passive: true });
  return () => {
    clearTimeout(timer);
    window.removeEventListener('pointerup', onUp, { capture: true });
    window.removeEventListener('pointercancel', onUp, { capture: true });
  };
}
