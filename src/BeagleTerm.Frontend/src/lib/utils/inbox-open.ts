/**
 * Doing what an Inbox item's button or Enter says (spec v11 §3.6): open the thread, go to its
 * terminal, show a put-off dialog, reconnect a host, replace an older server, retry a verify.
 * Never an answer to a request: those are answered in their dialog or their chat, and a click on a
 * card's body opens, it never approves.
 *
 * One place for the lens, the pulse and Ctrl+Alt+J, so the three cannot disagree on where an item
 * leads.
 */
import { connectionStore } from '$lib/stores/connection.svelte';
import { interruptions } from '$lib/stores/interruptions.svelte';
import { serverReplacePromptStore } from '$lib/stores/server-replace-prompt.svelte';
import { turnOutcomes } from '$lib/stores/turn-outcomes.svelte';
import type { InboxAct } from './inbox-items';
import { openNode, type ChatSelector } from './rail-open';
import { performHostAct } from './connection-summary';

export interface InboxActContext {
  chats?: ChatSelector;
  /** After an open: focus goes where the user will act (§5.1 Rule 3), unless they asked to stay. */
  focusWork?: () => void;
  /** Open-and-stay (Ctrl+Enter): the rail keeps focus. */
  stay?: boolean;
  /** Announced through the rail's live region when an act cannot be done here. */
  say?: (text: string) => void;
}

/** Whether the act moves the user to the work (and so should move focus there). */
export function actGoes(act: InboxAct): boolean {
  return act.act === 'open' || act.act === 'go-terminal' || act.act === 'answer-in-chat';
}

export function performInboxAct(act: InboxAct, ctx: InboxActContext = {}): void {
  switch (act.act) {
    case 'open':
    case 'go-terminal':
    case 'answer-in-chat':
      // An ended turn's row is read by being opened.
      if (act.act === 'open' && act.settles) turnOutcomes.settle(act.settles);
      openNode(act.ref, ctx.chats);
      if (!ctx.stay) ctx.focusWork?.();
      return;
    case 'show-dialog':
      serverReplacePromptStore.showDialog();
      return;
    case 'reconnect':
      performHostAct('reconnect', act.hostKey);
      return;
    case 'replace-now':
      connectionStore.replaceOlderServer(act.hostKey);
      return;
    case 'replace-all':
      for (const hostKey of act.hostKeys) connectionStore.replaceOlderServer(hostKey);
      ctx.say?.(`Replacing the server on ${act.hostKeys.length} hosts.`);
      return;
    case 'retry': {
      const i = interruptions.interruptions.find((x) => x.id === act.interruptionId);
      if (i?.retry) i.retry();
      else ctx.say?.('Nothing to retry here: open the pane it was in.');
      return;
    }
    case 'restart':
      // Restarting is the pane marker's act; the Inbox only leads there (2a).
      ctx.say?.('Restart it from its pane.');
      return;
  }
}
