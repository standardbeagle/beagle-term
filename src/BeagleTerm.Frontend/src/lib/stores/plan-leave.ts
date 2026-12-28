import { tick } from 'svelte';
import { centerFocus } from './center-focus.svelte';
import { desktopStore } from './desktop.svelte';
import { planView } from './plan-view.svelte';

/** The user's way out of a planning page (X, Escape): it closes, and the keyboard goes back to where it was, else to the desktop. */
export async function leavePlan(): Promise<void> {
  const back = planView.cameFrom;
  planView.close();
  // The desktop is hidden while a page is open and can take the keyboard only once it is drawn again.
  await tick();
  if (planView.isOpen) return;
  if (back && back !== document.body && back.isConnected) back.focus();
  if (!back || document.activeElement !== back) centerFocus.request(desktopStore.activeDesktopId);
}
