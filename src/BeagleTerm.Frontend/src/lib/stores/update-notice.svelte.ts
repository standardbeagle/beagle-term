/**
 * A deploy push that is about to close this window (development builds). The push decides when it goes on and the
 * backend's UpdateNotice relays it; this store holds the latest `update:notice` and sends the user's choice.
 *
 * A choice is never delivered late (`late-delivery.ts`): it is about the next minutes. It names its notice, so one
 * pressed for an earlier push changes nothing.
 */
import { flushSync } from 'svelte';
import { on, send, onConnectionChange } from './messages';
import { neverSent } from './late-delivery';

export type UpdateChoice = 'now' | 'delay' | 'wait';

export interface UpdateNotice {
  id: string;
  /** When the push goes on, unless the user chooses otherwise. */
  goesAt: number;
  /** When it goes on whatever the user chose. */
  limitAt: number;
  /** The last choice the push has taken up. */
  choice: UpdateChoice | null;
}

interface NoticePayload {
  id?: string | null;
  goesAt?: string | null;
  limitAt?: string | null;
  choice?: string | null;
  notSaved?: boolean;
}

const CHOICES: readonly string[] = ['now', 'delay', 'wait'];

function createUpdateNoticeStore() {
  let notice = $state<UpdateNotice | null>(null);
  let sent = $state<UpdateChoice | null>(null);
  let notSaved = $state(false);

  function apply(p: NoticePayload) {
    const goesAt = Date.parse(p.goesAt ?? '');
    const limitAt = Date.parse(p.limitAt ?? '');
    notice = p.id && !Number.isNaN(goesAt) && !Number.isNaN(limitAt)
      ? { id: p.id, goesAt, limitAt, choice: p.choice && CHOICES.includes(p.choice) ? (p.choice as UpdateChoice) : null }
      : null;
    // Every word from the backend is newer than the press: taken up, not saved, or about another notice.
    sent = null;
    notSaved = notice !== null && p.notSaved === true;
    flushSync();
  }

  on<NoticePayload>('update:notice', apply);
  // The watch outlives a page reload, and starts with the first page that asks.
  onConnectionChange((c) => {
    if (c.status === 'connected') send('update:notice:get', {});
  });

  return {
    get notice() { return notice; },
    /** The choice on its way to the push, until the notice says what became of it. */
    get sent() { return sent; },
    /** The last choice did not reach the push. */
    get notSaved() { return notSaved; },
    choose(choice: UpdateChoice) {
      if (!notice) return;
      notSaved = false;
      // A refused one is told to the user by the link's own message.
      if (!neverSent(send('update:notice:answer', { id: notice.id, choice }))) sent = choice;
    }
  };
}

export const updateNoticeStore = createUpdateNoticeStore();
