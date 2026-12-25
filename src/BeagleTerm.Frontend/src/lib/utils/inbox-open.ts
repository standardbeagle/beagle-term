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
import { replaceChoice } from '$lib/stores/replace-choice.svelte';
import { interruptions } from '$lib/stores/interruptions.svelte';
import { processStore } from '$lib/stores/process.svelte';
import { serverReplacePromptStore } from '$lib/stores/server-replace-prompt.svelte';
import { secretConsentStore } from '$lib/stores/secret-consent.svelte';
import { turnOutcomes } from '$lib/stores/turn-outcomes.svelte';
import { surfaces } from '$lib/stores/surfaces.svelte';
import { interviewPopup, isInterview } from '$lib/stores/interview-popup.svelte';
import { openReviewHome } from './review-homes';
import type { InboxAct } from './inbox-items';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { flashTerminal } from './flash-terminal';
import { openNode, type ChatSelector } from './rail-open';
import { workFocusOf } from './rail-nodes';
import { hostReconnect } from './connection-summary';
import { hostLabelOf } from './host-name';
import { notices } from '$lib/stores/posts.svelte';
import { openSurfacePost } from './post-open';
import { clearAsk, ignoreTerminal } from '$lib/stores/ask-clear';
import { clearedAsks } from '$lib/stores/cleared-asks.svelte';
import { pressShowTerminal, showTerminal } from '$lib/stores/show-terminal';
import { openWait } from '$lib/stores/plan-open';
import { planView } from '$lib/stores/plan-view.svelte';

export interface InboxActContext {
  chats?: ChatSelector;
  /** After an open: focus goes where the user will act (§5.1 Rule 3), unless they asked to stay. */
  focusWork?: (opts?: { executionId?: string }) => void;
  /** Open-and-stay (Ctrl+Enter): the rail keeps focus. */
  stay?: boolean;
  /** Announced through the rail's live region when an act cannot be done here. */
  say?: (text: string) => void;
  /** Visible as well as spoken; falls back to `say`. */
  notice?: (text: string) => void;
}

/** Whether the act moves the user to the work (and so should move focus there). */
export function actGoes(act: InboxAct): boolean {
  return act.act === 'open' || act.act === 'go-terminal' || act.act === 'answer-in-chat' || act.act === 'open-review'
    || act.act === 'show-terminal' || act.act === 'open-listed';
}

export function performInboxAct(act: InboxAct, ctx: InboxActContext = {}): void {
  switch (act.act) {
    case 'open':
    case 'go-terminal':
    case 'answer-in-chat':
      // An ended turn's row is read by being opened.
      if (act.act === 'open' && act.settles) turnOutcomes.settle(act.settles);
      openNode(act.ref, ctx.chats);
      // The user may be there already, or it may have left meanwhile: the press is answered either way.
      if (act.act === 'go-terminal' && act.ref.to === 'process') {
        const { desktopId, processId } = act.ref;
        if (!desktopStore.desktops.find((d) => d.id === desktopId)?.processes.some((p) => p.id === processId)) {
          (ctx.notice ?? ctx.say)?.('That terminal is no longer on its desktop.');
          return;
        }
        flashTerminal(act.ref);
      }
      if (!ctx.stay) ctx.focusWork?.(workFocusOf(act.ref));
      return;
    case 'show-terminal': {
      const id = act.daemonProcessId;
      void pressShowTerminal(id, () => showTerminal(id, { stay: ctx.stay })).then((refused) => {
        if (refused) {
          (ctx.notice ?? ctx.say)?.(refused);
          return;
        }
        // Also where the sidebar keeps the keyboard: a planning page would hide the terminal.
        planView.close();
        flashTerminal(id);
        if (!ctx.stay) ctx.focusWork?.();
      });
      return;
    }
    case 'open-review': {
      // A question is a post: it opens in the post column, never among the terminals (post-placement.ts).
      if (openSurfacePost(act.ownerProcessId, act.surfaceId)) return;
      // A host from before posts: its terminal first (its desktop comes forward), then its card: expanded, scrolled to, flashed.
      // An interview has no card in its pane, only a button: its questions open in the popup.
      const interview = surfaces.all.some((s) => s.ownerProcessId === act.ownerProcessId && s.id === act.surfaceId && isInterview(s));
      // A question no terminal carries opens where the component that asks it registered (review-homes).
      if (openReviewHome(act.ownerProcessId)) return;
      if (act.ref) openNode(act.ref, ctx.chats, { ask: false });
      else if (!interview) ctx.say?.('Its terminal is not on an open desktop.');
      if (interview) {
        interviewPopup.open({ ownerProcessId: act.ownerProcessId, id: act.surfaceId });
        return;
      }
      surfaces.requestFocus({ ownerProcessId: act.ownerProcessId, id: act.surfaceId });
      if (!ctx.stay) ctx.focusWork?.(workFocusOf(act.ref));
      return;
    }
    case 'answer-interview':
      // An interview is a thread of posts: its rounds open in the post column.
      if (openSurfacePost(act.ownerProcessId, act.surfaceId)) return;
      // A host from before posts: the popup takes focus itself and gives it back to this button when it closes.
      interviewPopup.open({ ownerProcessId: act.ownerProcessId, id: act.surfaceId });
      return;
    case 'show-dialog':
      serverReplacePromptStore.showDialog();
      return;
    case 'ask-secret': {
      const tell = ctx.notice ?? ctx.say;
      void secretConsentStore.askAgain(act.hostKey).then((problem) => { if (problem) tell?.(problem); });
      return;
    }
    case 'reconnect': {
      // The row only shows the host's state, not this act's outcome, so an outcome that changes
      // nothing must be said: a silent click reads as a dead button.
      const label = hostLabelOf(act.hostKey);
      const tell = ctx.notice ?? ctx.say;
      void hostReconnect().reconnectHost(act.hostKey).then((outcome) => {
        const view = hostReconnect().view(act.hostKey);
        if (outcome === 'nothing-to-reconnect') tell?.(`Nothing to reconnect: no session is open on ${label}.`);
        else if (outcome === 'refused') tell?.(view?.phase === 'refused' ? view.message : `${label} refused the reconnect.`);
        else if (outcome === 'failed') tell?.(`Could not reach ${label}.`);
        else if (outcome === 'timed-out') tell?.(`${label} did not answer in time.`);
        else if (outcome === 'already-reconnecting') tell?.(`Already reconnecting to ${label}.`);
      });
      return;
    }
    case 'replace-now':
      // Never straight to a replace: the choice says what would stop, and offers when-idle first.
      void replaceChoice.ask([act.hostKey]);
      return;
    case 'replace-all':
      void replaceChoice.ask(act.hostKeys);
      return;
    case 'keep-older':
      connectionStore.cancelPendingReplace(act.hostKey);
      ctx.say?.(`Kept the older server on ${hostLabelOf(act.hostKey)}.`);
      return;
    case 'retry': {
      const i = interruptions.interruptions.find((x) => x.id === act.interruptionId);
      if (i?.retry) i.retry(true);
      else ctx.say?.('Nothing to retry here: open the pane it was in.');
      return;
    }
    case 'open-notices':
      // The Projects lens opens the project's queue, at this notice.
      notices.openPanel(act.windowKey, act.noticeId);
      return;
    case 'restart':
      // Restarting is the pane marker's act; the Inbox only leads there (2a).
      ctx.say?.('Restart it from its pane.');
      return;
    case 'take-over': {
      // The pane marker's Take over: an attach naming the holder the daemon reported, which the daemon honours
      // only while that client still holds it. The card goes once the attach is answered, not as it leaves.
      const i = interruptions.interruptions.find((x) => x.id === act.interruptionId);
      const sessionId = i?.sessionIds[0];
      if (!i || !sessionId || !i.holderClientId) {
        ctx.say?.('Nothing to take over: no other window holds it now.');
        return;
      }
      const smId = processStore.getProcess(sessionId)?.sessionManagerId || i.sessionManagerId || undefined;
      const tell = ctx.notice ?? ctx.say;
      void processStore.takeOverProcess(sessionId, smId, i.holderClientId).then((result) => {
        if (result.ok) interruptions.dismissSession(sessionId);
        else tell?.(result.message);
      });
      return;
    }
    case 'open-listed':
      void openWait(act.wait).then((refused) => { if (refused) (ctx.notice ?? ctx.say)?.(refused); });
      return;
    case 'clear-ask':
      void clearAsk(act.daemonProcessId, act.ask).then((refused) => { if (refused) (ctx.notice ?? ctx.say)?.(refused); });
      return;
    case 'ignore':
      void ignoreTerminal(act.daemonProcessId, act.ignored).then((refused) => { if (refused) (ctx.notice ?? ctx.say)?.(refused); });
      return;
    case 'dismiss-held':
      for (const i of [...interruptions.interruptions]) {
        if (i.reason !== 'held-elsewhere') continue;
        if ((act.sessionId && i.sessionIds.includes(act.sessionId)) || (act.ownerProcessId && i.ownerProcessId === act.ownerProcessId)) {
          for (const sessionId of i.sessionIds) interruptions.dismissSession(sessionId);
        }
      }
      return;
    case 'clear-local':
      clearedAsks.clear(act.askKey);
      return;
    case 'read-notice': {
      const read = notices.inInbox.filter((n) => n.id === act.noticeId && n.windowKey === act.windowKey);
      void notices.clear(read).then((refused) => { if (refused) (ctx.notice ?? ctx.say)?.(refused); });
      return;
    }
    case 'dismiss': {
      const i = interruptions.interruptions.find((x) => x.id === act.interruptionId);
      for (const sessionId of i?.sessionIds ?? []) interruptions.dismissSession(sessionId);
      return;
    }
  }
}
