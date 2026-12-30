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

/** How long after a finger or pen lifts its click can still come. Without one (a long press) the mode changes then. */
const CLICK_COMES_MS = 300;

/** Starts listening (once, for the page's life). Returns the teardown. */
export function startInputMode(): () => void {
  if (typeof window === 'undefined') return () => {};
  document.documentElement.dataset.inputMode = mode;
  // Applied once the press is over, never under it: touch mode enlarges the header controls, and a layout that moved
  // between a finger's down and its click sent the first tap after a switch to whatever slid under it. A mouse's click
  // comes with its up; a tap's is an event of its own, later, and goes to what is under the finger by then.
  let timer: ReturnType<typeof setTimeout> | undefined;
  let lifted: string | null = null;
  const applyIn = (ms: number) => {
    clearTimeout(timer);
    timer = setTimeout(() => {
      if (lifted !== null) inputMode.note(lifted);
      lifted = null;
    }, ms);
  };
  const onUp = (e: PointerEvent) => { lifted = e.pointerType; applyIn(lifted === 'mouse' ? 0 : CLICK_COMES_MS); };
  const onCancel = (e: PointerEvent) => { lifted = e.pointerType; applyIn(0); };
  const onClick = () => { if (lifted !== null) applyIn(0); };
  const heard = { capture: true, passive: true };
  window.addEventListener('pointerup', onUp, heard);
  window.addEventListener('pointercancel', onCancel, heard);
  window.addEventListener('click', onClick, heard);
  return () => {
    clearTimeout(timer);
    window.removeEventListener('pointerup', onUp, heard);
    window.removeEventListener('pointercancel', onCancel, heard);
    window.removeEventListener('click', onClick, heard);
  };
}
