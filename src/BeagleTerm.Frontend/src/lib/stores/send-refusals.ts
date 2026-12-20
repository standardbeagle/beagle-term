/**
 * Tells the user when something they did was not sent because the page's link to the backend is
 * down. What may be sent late and what may not is late-delivery.ts; this is only its voice.
 */
import { getConnectionStatus, onSendRefused } from '$lib/stores/messages';
import { notificationStore } from './notifications.svelte';

/** Typing refuses a message per key: one notice speaks for all of them for this long. */
export const REFUSAL_NOTICE_EVERY_MS = 10_000;

let toldAt = -Infinity;

/** Says that an act did not happen, and will not happen later either. */
export function tellNotSent(outcome: 'refused' | 'full' = 'refused'): void {
  const now = Date.now();
  if (now - toldAt < REFUSAL_NOTICE_EVERY_MS) return;
  toldAt = now;
  notificationStore.showToast(
    'Not sent',
    outcome === 'full'
      ? 'The link to the BeagleTerm backend has been down for long, and no more changes can be held for it. This one is not saved.'
      : 'The link to the BeagleTerm backend is down. What you type or press now is not sent, and will not be sent later. Try again when it is back.',
    'warning',
    { groupKey: 'link:not-sent' }
  );
}

/**
 * For an act made of several messages (closing a tab ends its process and removes its row): true,
 * and said, when the link is down. Nothing of it may happen then, or the row would go while the
 * process runs on.
 */
export function refusedWhileLinkDown(): boolean {
  if (getConnectionStatus() === 'connected') return false;
  tellNotSent();
  return true;
}

/** Wires the notice to the bus. Returns the unsubscribe. */
export function startSendRefusals(): () => void {
  toldAt = -Infinity;
  return onSendRefused((refusal) => {
    if (refusal.tellUser) tellNotSent(refusal.outcome);
  });
}
