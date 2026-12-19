/**
 * Where a question a program asks is answered — the ONE rule, for every asker that could open a
 * dialog of its own (a `/claude` chat's permission or question, a terminal's OSC 52 clipboard read).
 *
 * A question from something the user can SEE is answered where it is: its panel lights up (the
 * StateRing's needs-input accent), nothing opens over the window and nothing takes the keyboard, so
 * whatever the user is typing keeps going where they are typing it. They answer it by going to the
 * panel. A dialog was the old answer for every question, and it broke both halves: a scrim over the
 * work, and a keystroke meant for the terminal beside it could land in the question instead.
 *
 * A question from something NOT on screen (another desktop, a parked block, a collapsed pane) keeps
 * its dialog, and the attention it raises (tab, rail, Inbox) as before — there is no panel to light.
 *
 * The highlight goes when the question is answered or when the user is in the panel — they have
 * seen it; a pulsing ring around the place they are typing is noise.
 */
import type { ActivityState } from './activity-state';

export type QuestionPlacement = 'in-place' | 'dialog';

/** What can hide an element that is still connected: an inactive desktop, a parked block, a closed region. */
const HIDING = '.desktop-content.hidden, .parked, [hidden], [inert], [aria-hidden="true"]';

export interface OnScreenDeps {
  rect(el: Element): Pick<DOMRect, 'width' | 'height' | 'top' | 'left' | 'bottom' | 'right'>;
  viewport(): { width: number; height: number };
}

const domDeps: OnScreenDeps = {
  rect: (el) => el.getBoundingClientRect(),
  viewport: () => ({ width: window.innerWidth, height: window.innerHeight })
};

/** Whether the user can see `el` now: in the document, under nothing that hides it, with area inside the window. */
export function isOnScreen(el: Element | null | undefined, deps: OnScreenDeps = domDeps): boolean {
  if (!el || !el.isConnected) return false;
  if (el.closest(HIDING)) return false;
  const r = deps.rect(el);
  if (r.width <= 0 || r.height <= 0) return false;
  const v = deps.viewport();
  return r.bottom > 0 && r.right > 0 && r.top < v.height && r.left < v.width;
}

/** The rule: on screen → answered in place, highlighted; otherwise a dialog. */
export function questionPlacement(askerOnScreen: boolean): QuestionPlacement {
  return askerOnScreen ? 'in-place' : 'dialog';
}

/** Where a question asked by the program behind `asker` (its panel, or any element inside it) is answered. */
export function placeQuestion(asker: Element | null | undefined, deps?: OnScreenDeps): QuestionPlacement {
  return questionPlacement(isOnScreen(asker, deps));
}

/**
 * Whether a panel's needs-input ring is lit: it waits on the user and the user is not already in it.
 * `userIsThere`: focus is inside the panel.
 */
export function highlightsQuestion(state: ActivityState | null | undefined, userIsThere: boolean): boolean {
  return state === 'needs-input' && !userIsThere;
}
