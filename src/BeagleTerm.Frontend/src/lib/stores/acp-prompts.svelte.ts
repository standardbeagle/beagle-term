/**
 * What an `/acp` agent asks the user — permission for a tool call, or a question (elicitation) — and how much it may do
 * without asking: the prompt on screen, its answer, an answer that did not arrive, the standing answers and the level.
 *
 * `kept.pendingPermission` is the prompt on screen. `kept.answeredPermissions` are the prompts the
 * user answered, until the turn moves on. The card is dismissed on the click, so when the
 * host reports that answer was not delivered (an `acp:error` carrying its `requestId`) this is
 * what puts the question back — it used to simply vanish, leaving the agent blocked behind a
 * panel that said "Responding...". Plain: only handlers read it.
 *
 * `kept.replayedPermissions`: the permission requests seen in a replay. Replayed events
 * are HISTORY (see the lifecycle's `replaying`): the host says at the end of the replay
 * (`acp:attached`) which are still open. Plain: handlers only.
 */
import { flushSync } from 'svelte';
import { acpChatStateOf, type AcpFileChange, type AcpPermissionOption, type AcpPermissionPrompt } from './acp-chat-state.svelte';
import { parseAcpPermission, type AcpPermissionLevel } from './acp-permission.svelte';
import type { AgentChatLifecycle } from './agent-chat-lifecycle';
import { autoApprovedNote, onRecord } from './acp-stream';
import { systemNote, type AiChatSession } from './ai-chat.svelte';
import { pointOfNotification } from './chat-record';
import { notSentAway } from './given-list.svelte';
import { send } from './messages';
import { tryRequest } from './rpc';
import { sessionManagerStore } from './session-manager.svelte';
import { ownActs } from '$lib/utils/question-hold.svelte';
import { readElicitation } from '$lib/utils/acp-elicitation';
import { hostLabelOf } from '$lib/utils/host-name';

export interface AcpPromptsChat {
  readonly session: AiChatSession;
  readonly sessionManagerId?: string;
}

/** The diffs among a tool call's content. Anything else in there, and one that is not whole, is no diff. */
function changesIn(content: unknown): AcpFileChange[] {
  return (Array.isArray(content) ? content : []).flatMap((c: { type?: unknown; path?: unknown; oldText?: unknown; newText?: unknown } | null) =>
    (c?.type === 'diff' && typeof c.path === 'string' && typeof c.newText === 'string'
      ? [{ path: c.path, before: typeof c.oldText === 'string' ? c.oldText : null, after: c.newText }] : []));
}

/** Call while the chat's component is created: it keeps the session's "the agent waits on you" true. */
export function createAcpPrompts(chat: AcpPromptsChat) {
  const { session } = chat;
  const kept = acpChatStateOf(session);
  const { activity } = kept;

  /**
   * Asks the host for a new permission level. What the header shows changes only when the host says so
   * (`acp:permissionLevel`, or this reply); a refusal is said in the chat, where the user is looking.
   */
  async function setPermission(level: AcpPermissionLevel) {
    if (!session.sessionId) return;
    const outcome = await tryRequest<{ level?: string }>('acp:setPermission', {
      sessionId: session.sessionId, level, sessionManagerId: chat.sessionManagerId
    });
    flushSync(() => {
      if (outcome.ok) {
        kept.permission = parseAcpPermission(outcome.value.level) ?? kept.permission;
      } else {
        session.messages = [...session.messages, {
          id: crypto.randomUUID(), role: 'system', timestamp: new Date(),
          content: `Permissions not changed: ${outcome.error.message}`
        }];
      }
    });
  }

  /** A plan is asked about once the turn that made it is over, and only while its agent is there to hear the answer. */
  const planWaits = () => kept.plan.open !== null && !session.isProcessing && session.isConnected;

  // The prompt's details are this component's; the FACT that the agent is blocked on the user
  // belongs on the shared session, where the chat's own ring and the overlay's switcher tab
  // both read it (`session.blockedOnUser`). One write, here, so every path that sets or clears
  // the prompt is covered.
  //
  // A signed-out agent (D9) is blocked on the user just the same: nothing happens until they sign
  // in and press Retry, so the ring reads needs-input rather than ready.
  $effect(() => {
    // A signed-out session stays signed out (a Retry starts another), so its id names the ask, also after a reload.
    session.providerAskId = kept.pendingPermission?.requestId
      ?? (planWaits() ? `plan:${kept.plan.open!.callId}` : null)
      ?? (kept.signedOut && session.sessionId ? `signed-out:${session.sessionId}` : null);
    session.providerNeedsInput = kept.pendingPermission !== null || planWaits() || kept.signedOut !== null;
  });

  /**
   * Drops a prompt whose answer could not be delivered, locally and without sending anything —
   * the way out when re-answering keeps failing (the request was already released, or the agent
   * is gone). If the agent is in fact still blocked, Stop releases it.
   */
  function dismissPermission() {
    if (kept.pendingPermission) closeByUser(kept.pendingPermission.requestId);
  }

  function forgetAnswered(requestId: string | null | undefined) {
    kept.answeredPermissions = kept.answeredPermissions.filter((p) => p.requestId !== requestId);
  }

  /** The user is done with it: what waits behind it comes up, and the press that did it is not one on that. */
  function closeByUser(requestId: string) {
    ownActs.mark(requestId);
    kept.settleAsk(requestId);
  }

  /** One question is settled, and the turn that asked goes on: it waits for the next answer, or it works. */
  function goesOn() {
    // The agent is unblocked as of now, so its silence clock starts here — not back when it
    // asked. Without this the wait the user just spent deciding would be reported as the
    // agent's own silence the instant they clicked.
    activity.noteUserResponded();
    if (kept.pendingPermission) activity.noteAwaitingUser();
    session.isProcessing = true;
    session.updateStatus(kept.pendingPermission ? 'Permission requested...' : 'Responding...', session.lastResponse);
  }

  /** The user's answer to the agent's question (elicitation): rides the permission answer path. */
  function answerQuestion(action: 'accept' | 'decline', content?: Record<string, unknown>) {
    respondPermission(null, { action, ...(content ? { content } : {}) });
  }

  /** The standing answer being saved, so its button cannot be pressed twice. */
  let remembering = $state(false);

  /**
   * "Always allow this in this project" / "Always ask": the host makes the rule from the request it holds. Always allow
   * also answers the question, and only once the rule is saved — an answer that says "always" and was not kept would ask
   * again next time with no word about why.
   */
  async function remember(requestId: string, answer: 'allow' | 'ask') {
    if (!session.sessionId || remembering) return;
    remembering = true;
    const outcome = await tryRequest('acp:reviewRule', {
      // Not `requestId`: the request layer writes its own id under that name.
      sessionId: session.sessionId, permissionId: requestId, answer, sessionManagerId: chat.sessionManagerId
    });
    flushSync(() => {
      remembering = false;
      if (!outcome.ok) {
        session.messages = [...session.messages, {
          id: crypto.randomUUID(), role: 'system', timestamp: new Date(), content: `Not remembered: ${outcome.error.message}`
        }];
        return;
      }
      if (answer === 'ask') {
        if (kept.lastAllowed?.requestId === requestId) kept.lastAllowed = null;
        session.messages = [...session.messages, {
          id: crypto.randomUUID(), role: 'system', timestamp: new Date(),
          content: 'BeagleTerm will always ask about this in this project. Change it in Settings › Shell.'
        }];
      }
    });
    if (!outcome.ok || answer !== 'allow' || kept.pendingPermission?.requestId !== requestId) return;
    const allow = kept.pendingPermission.options.find((o) => o.kind === 'allow_once') ?? kept.pendingPermission.options.find((o) => /^allow/.test(o.optionId));
    if (allow) respondPermission(allow.optionId);
  }

  /** Set while the chat's computer is away. A retired session is not that: its computer answers, on a new server. */
  function awayWord(): string | null {
    const sm = chat.sessionManagerId ? sessionManagerStore.getSessionManager(chat.sessionManagerId) : undefined;
    return sm?.connectionKey && sm.connectionKey !== 'local' && sm.state !== 'connected' && sm.state !== 'retired' ? notSentAway(hostLabelOf(sm.connectionKey)) : null;
  }

  /** Returns whether the answer went out. */
  function respondPermission(optionId: string | null, answer?: { action: string; content?: Record<string, unknown> }): boolean {
    if (!kept.pendingPermission) return false;
    if (!session.sessionId) {
      // Nothing to deliver it to. Say so on the card instead of leaving a dead button.
      kept.pendingPermission = { ...kept.pendingPermission, failure: 'This chat is not connected to its agent.' };
      return false;
    }
    const away = awayWord();
    if (away) {
      // Never kept for later: what the agent asks for may be another thing by then. What was filled in stays on the card.
      kept.pendingPermission = { ...kept.pendingPermission, failure: away };
      return false;
    }
    const { failure: _previous, ...prompt } = kept.pendingPermission;
    kept.answeredPermissions.push(answer?.content ? { ...prompt, draft: answer.content } : prompt);
    send('acp:permissionResponse', answer
      ? { sessionId: session.sessionId, requestId: prompt.requestId, answer }
      : optionId
        ? { sessionId: session.sessionId, requestId: prompt.requestId, optionId }
        : { sessionId: session.sessionId, requestId: prompt.requestId, cancelled: true });
    closeByUser(prompt.requestId);
    // The turn that asked is still running; an idle chat that answered a prompt stayed on
    // "Ready" with the composer open while the agent went back to work.
    goesOn();
    return true;
  }

  /**
   * The answer the host did not deliver, taken: the question to put back, or null.
   */
  function takeRefused(requestId: string | undefined): AcpPermissionPrompt | null {
    const answered = kept.answeredPermissions.find((p) => p.requestId === requestId) ?? null;
    if (answered) forgetAnswered(answered.requestId);
    return answered;
  }

  /** Puts a question back up, behind those that wait by now, re-answerable, with why its answer did not arrive. */
  function askAgain(prompt: AcpPermissionPrompt, why: string) {
    ownActs.undo(prompt.requestId);
    kept.pendingPermission = { ...prompt, failure: awayWord() ?? why };
    activity.noteAwaitingUser();
  }

  /** The question on a card the agent waits for the user on (`notice_post` with a wait), or null: it goes on, or works. */
  function waitOnCard(question: string | null | undefined) {
    session.pendingInputRequest = question ? { question } : null;
    if (question) activity.noteAwaitingUser();
    else if (!kept.pendingPermission) activity.noteUserResponded();
  }

  /** Shows what the agent asks, until the returned function is called. */
  function listen(host: AgentChatLifecycle): () => void {
    const lifecycle = onRecord(session, host);
    // The level changed — here, on the phone, or in another window. Replayed ones are history; acp:attached restates.
    const unsubPermissionLevel = lifecycle.on<{ sessionId: string; level?: string }>('acp:permissionLevel', (payload) => {
      if (payload.sessionId !== session.sessionId) return;
      flushSync(() => { kept.permission = parseAcpPermission(payload.level) ?? kept.permission; });
    });

    /** The chat's clocks: the agent waited for the user until here. */
    function answeredInRecord(payload: { requestId?: string }) {
      const id = payload.requestId;
      if (id) session.reading(pointOfNotification(payload, true), () => session.stats.recordAsked(id, false));
    }

    // A request the host approved at this chat's level. Recorded in the transcript — live and replayed alike, since
    // the host journals it — so an approval nobody clicked can still be read. If its prompt was on screen (the level
    // was raised while it waited), the prompt is answered: take it down.
    const unsubAutoApproved = lifecycle.on<{
      sessionId: string; requestId?: string; title?: string | null; optionName?: string | null; optionId?: string; level?: string;
      reason?: string | null; subject?: string | null;
    }>('acp:permissionAutoApproved', (payload) => {
      if (payload.sessionId !== session.sessionId) return;
      const level = parseAcpPermission(payload.level);
      flushSync(() => {
        systemNote(session, autoApprovedNote(payload));
        if (level === 'review' && payload.reason && payload.requestId && !lifecycle.replaying)
          kept.lastAllowed = { requestId: payload.requestId, reason: payload.reason, subject: payload.subject ?? null };
        const shown = !!payload.requestId && kept.pendingPermission?.requestId === payload.requestId;
        if (payload.requestId) kept.settleAsk(payload.requestId);
        if (shown) goesOn();
        forgetAnswered(payload.requestId);
        if (lifecycle.replaying) answeredInRecord(payload);
        kept.replayedPermissions = kept.replayedPermissions.filter((p) => p.requestId !== payload.requestId);
      });
    });

    const unsubResolved = lifecycle.on<{ sessionId: string; requestId?: string }>('acp:permissionResolved', (payload) => {
      if (payload.sessionId !== session.sessionId || !payload.requestId) return;
      // Answered: a refusal of this window's own answer that comes after this must not ask it again.
      forgetAnswered(payload.requestId);
      if (lifecycle.replaying) answeredInRecord(payload);
      const shown = kept.pendingPermission?.requestId === payload.requestId;
      kept.settleAsk(payload.requestId);
      if (shown) flushSync(goesOn);
    });

    const unsubWaitingOn = lifecycle.on<{ sessionId: string; waitingOn?: string | null }>('acp:waitingOn', (payload) => {
      // A wait of the turn the user stopped is nothing to them any more.
      if (payload.sessionId !== session.sessionId || session.turnAbandoned) return;
      flushSync(() => waitOnCard(payload.waitingOn));
    });

    const unsubPermission = lifecycle.on<{ sessionId: string; request: string }>('acp:permissionRequest', (payload) => {
      if (payload.sessionId !== session.sessionId) return;
      let req: {
        requestId?: string;
        kind?: string;
        elicitation?: unknown;
        review?: { reason?: unknown; risky?: unknown; canRemember?: unknown; subject?: unknown };
        options?: AcpPermissionOption[];
        toolCall?: { toolCallId?: unknown; title?: string; kind?: string; content?: unknown } | null;
      };
      try {
        req = JSON.parse(payload.request);
      } catch {
        req = {};
      }
      if (!req.requestId) {
        // A prompt this chat cannot answer is still a prompt the agent is blocked on. Say so
        // instead of showing nothing: the alternative was a spinner over a stalled agent.
        flushSync(() => {
          session.messages = [...session.messages, {
            id: crypto.randomUUID(),
            role: 'system' as const,
            content: 'The agent asked for permission in a form this chat could not read. Stop the response to release it.',
            timestamp: new Date()
          }];
          session.updateStatus('Permission requested...', session.lastResponse);
        });
        return;
      }
      // The agent asking a question (elicitation) arrives on this same path: it blocks the turn
      // the way a permission does, and is journaled, restated and released the same way.
      const elicitation = readElicitation(req);
      const inRequest = changesIn(req.toolCall?.content);
      // Copilot puts the change on the call it then asks about, not in the request.
      const callId = req.toolCall?.toolCallId;
      const changes: AcpFileChange[] = inRequest.length || typeof callId !== 'string' ? inRequest : kept.results.get(callId)?.changes ?? [];
      const prompt = {
        requestId: req.requestId,
        ...(typeof req.toolCall?.toolCallId === 'string' ? { callId: req.toolCall.toolCallId } : {}),
        title: req.toolCall?.title ?? (elicitation ? elicitation.message : 'The agent requests permission'),
        options: req.options ?? [],
        ...(changes.length || req.toolCall?.kind === 'edit' ? { changes } : {}),
        ...(elicitation ? { elicitation } : {}),
        ...(req.review && typeof req.review === 'object' ? { review: {
          reason: typeof req.review.reason === 'string' ? req.review.reason : null, risky: req.review.risky === true, canRemember: req.review.canRemember === true,
          subject: typeof req.review.subject === 'string' ? req.review.subject : null
        } } : {}),
      };
      // History: answered long ago, or released. The host says at the end of the replay whether
      // each is still open — see acp:attached.
      if (lifecycle.replaying) {
        kept.replayedPermissions.push(prompt);
        session.reading(pointOfNotification(payload, true), () => session.stats.recordAsked(prompt.requestId, true));
        return;
      }
      // Asked by a turn the user stopped. Not shown — the chat said that turn is over — but
      // answered "cancelled", which is what ACP's cancel expects of the client: a request left
      // unanswered would keep the agent blocked inside the turn it was asked to abandon.
      if (session.turnAbandoned) {
        send('acp:permissionResponse', { sessionId: payload.sessionId, requestId: prompt.requestId, cancelled: true });
        return;
      }
      {
        // flushSync: permission prompt + status mutated from a WS handler — paint now.
        flushSync(() => {
          kept.pendingPermission = prompt;
          session.updateStatus(elicitation ? 'The agent is asking...' : 'Permission requested...', session.lastResponse);
          // Stop the silence clock: from here the agent is waiting on the human, and anything
          // it "fails" to produce is the prompt's fault, not the agent's.
          activity.noteAwaitingUser();
          // Flash the tab (and the taskbar, if the window is not focused). The prompt lives
          // inside one desktop's overlay, so on any other tab it is invisible — the agent just
          // appears to have stopped.
        });
      }
    });

    return () => {
      unsubPermissionLevel();
      unsubAutoApproved();
      unsubResolved();
      unsubWaitingOn();
      unsubPermission();
    };
  }

  return {
    listen,
    setPermission,
    respondPermission,
    answerQuestion,
    dismissPermission,
    remember,
    /** The agent's plan is what the user is asked about now. */
    get planWaits() { return planWaits(); },
    /** The standing answer is being saved. */
    get remembering() { return remembering; },
    takeRefused,
    askAgain
  };
}

export type AcpPrompts = ReturnType<typeof createAcpPrompts>;
