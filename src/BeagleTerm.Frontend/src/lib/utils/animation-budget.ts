/**
 * No CSS animation loops forever. A looping animation — a spinner, a pulse, a running ring — makes the page
 * produce a frame every 16 ms for as long as it runs, and in WebView2 every one of those frames is work for
 * the renderer AND the GPU process, whatever the element's size: one spinner on a command that has run for an
 * hour costs as much idle CPU as the rest of the app. Measured on a user's machine, BeagleTerm open and idle,
 * the two WebView2 processes were ~85% of the app's CPU.
 *
 * Every `infinite` loop gets a budget: once it has run `ANIMATION_BUDGET_MS`, the sweep stops it on its first
 * frame (the rest pose of every loop in this app: a spinner at 0deg, a pulse at its start). What the
 * animation said is still said by the element's own colour, glyph and text; the motion only drew the eye
 * when the state began. A state that changes again starts a new animation, which gets a new budget. The
 * sweep itself runs only while the page can be seen (whileVisible), every few seconds.
 *
 * `data-animate` on an element (or an ancestor) exempts it: for something whose motion IS the information.
 *
 * The working indicators — a working ring's light (`ring-spin`) and a working orb's arc (`orb-spin`) — are exempt in
 * the full motion tier, and only there. Their motion IS the information (live work), they exist only while something
 * works, and the motion tier is the guard that knows the machine (MotionTierDecider: battery, power saver, a busy or
 * hot machine, a remote desktop): in the full tier the host has said there is power and CPU to spare, and a working
 * ring cut off after 20 s made live work look dead. Every other loop (a streaming cursor's blink, a spinner) keeps its
 * budget in every tier: nothing about the machine makes a cursor blinking for an hour worth its frames. Before the host
 * answers (and from a host too old to) nothing is exempt, as it always was.
 */
import { whileVisible } from '$lib/stores/page-visibility.svelte';

export const ANIMATION_BUDGET_MS = 20_000;
export const ANIMATION_SWEEP_MS = 5_000;

/** The working indicators' keyframes (Svelte prefixes a scoped name with a hash, so the match is on the end). */
export const WORKING_INDICATOR = /(^|-)(ring-spin|orb-spin)$/;

interface SweptAnimation {
  playState: string;
  /** A CSS animation's keyframes name (CSSAnimation.animationName). */
  animationName?: string;
  currentTime: number | null | { valueOf(): number };
  effect: { getTiming(): { iterations?: number }; target?: Element | null } | null;
  pause(): void;
}

/**
 * Stops each looping animation that has used its budget. Returns how many it stopped. `keepWorking` exempts the working
 * indicators (the full tier's rule: `keepsWorkingIndicators`).
 */
export function sweepAnimations(animations: readonly SweptAnimation[], budgetMs = ANIMATION_BUDGET_MS, keepWorking = false): number {
  let stopped = 0;
  for (const a of animations) {
    if (a.playState !== 'running' || !a.effect) continue;
    if (a.effect.getTiming().iterations !== Infinity) continue;
    if (keepWorking && WORKING_INDICATOR.test(a.animationName ?? '')) continue;
    const t = a.currentTime === null ? 0 : Number(a.currentTime);
    if (!(t >= budgetMs)) continue;
    const target = a.effect.target;
    if (target && typeof target.closest === 'function' && target.closest('[data-animate]')) continue;
    a.pause();
    a.currentTime = 0;
    stopped++;
  }
  return stopped;
}

/** Whether the working indicators are exempt under this motion tier: only in the full tier (null: the host has not said). */
export function keepsWorkingIndicators(tier: 'full' | 'calm' | 'static' | null): boolean {
  return tier === 'full';
}

/** Starts the sweep for this document. Returns a stop. */
export function startAnimationBudget(tier: () => 'full' | 'calm' | 'static' | null, doc: Document = document): () => void {
  if (typeof doc.getAnimations !== 'function') return () => {};
  return whileVisible(() => {
    sweepAnimations(doc.getAnimations() as unknown as SweptAnimation[], ANIMATION_BUDGET_MS, keepsWorkingIndicators(tier()));
  }, ANIMATION_SWEEP_MS);
}
