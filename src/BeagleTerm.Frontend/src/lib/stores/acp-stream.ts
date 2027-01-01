/**
 * What an `/acp` agent says while it works, put in the chat: text, reasoning, tool calls and terminals, the turn's
 * beginning and end, its queue and fold, its settings and its sign-in. The chat's start and end are
 * `acp-session-link.svelte.ts`; what the agent asks is `acp-prompts.svelte.ts`.
 */
import { flushSync } from 'svelte';
import { acpChatStateOf, type AcpConfigOption } from './acp-chat-state.svelte';
import type { AgentChatLifecycle } from './agent-chat-lifecycle';
import { agentTurns, readTurnState } from './agent-turns.svelte';
import { parseAcpPermission, ACP_PERMISSION_WORDS } from './acp-permission.svelte';
import { endStreaming, SIGNED_OUT, systemNote, type AiChatSession } from './ai-chat.svelte';
import { createPageSession } from './chat-history';
import { gapNote, pointOfNotification, withPlace } from './chat-record';
import { applyQueueNotification } from './chat-queue-state.svelte';
import { linksFromProject } from './acp-plan.svelte';
import { chatPlaces } from './chat-places.svelte';
import { endTurn, interruptTurn } from './chat-turns';
import { parseTurnFold } from './chat-turn-fold';
import { readCallResult } from './acp-call-results.svelte';
import { questionEntry, readElicitation } from '$lib/utils/acp-elicitation';
import { readSignIn } from '$lib/utils/acp-sign-in';
import { recordAcpUsage, recordAcpTurnUsage } from '$lib/utils/acp-usage';
import { userChunkText, withUserChunk } from '$lib/utils/acp-user-chunk';
import { noteCompaction, readAcpCompaction } from '$lib/utils/chat-compaction';

/**
 * The session/update kinds that only occur inside a turn (ACP: agent_message_chunk,
 * agent_thought_chunk, tool_call, tool_call_update, plan). Everything else —
 * available_commands_update, current_mode_update, config_option_update, session_info_update —
 * is the agent describing itself, and says nothing about a turn.
 */
const TURN_UPDATE_KINDS: ReadonlySet<string> = new Set([
  'agent_message_chunk', 'agent_thought_chunk', 'tool_call', 'tool_call_update', 'plan'
]);

/** Shows the agent's stream in the chat until the returned function is called. */
export function listenToAcpStream(sess: AiChatSession, host: Pick<AgentChatLifecycle, 'on' | 'replaying'>): () => void {
  const lifecycle = onRecord(sess, host);
  const kept = acpChatStateOf(sess);
  const { activity, terminals } = kept;

  /** The last `acp:update` was a `user_message_chunk`: the next one continues that message. */
  let lastUpdateWasUserChunk = false;

  /** The message being written between turns: more of the same goes on in it. */
  let aside: string | null = null;

  /**
   * The host says that no turn runs. What the agent says now (Copilot's warnings right after its start, a loaded
   * conversation) is no work, and no idle need follow it. A host that does not say counts as at work.
   */
  const betweenTurns = () => !lifecycle.replaying && !!sess.sessionId && agentTurns.stateOf(sess.sessionId)?.running === false;

  const unsubDelta = lifecycle.on<{ sessionId: string; content: string; segKey?: string | null }>('acp:delta', (payload) => {
    if (payload.sessionId !== sess.sessionId) return;
    lastUpdateWasUserChunk = false;
    // The user stopped this turn and was told so: its late output must not revive it.
    if (sess.turnAbandoned) return;
    activity.noteActivity();
    // flushSync: streamed ACP tokens mutate sess.messages from a WS handler — paint live.
    flushSync(() => {
      // Output means a turn is running, whatever this chat believed: after a reattach to an
      // agent mid-answer nothing had set this, so the composer accepted a second prompt.
      const idle = betweenTurns();
      if (!idle) {
        sess.isProcessing = true;
        sess.updateStatus('Responding...', sess.lastResponse);
      }
      // The daemon names the turn's text segment the prose belongs to (`segKey`): a new segment —
      // prose after a tool call — is a new message, which the turn's fold can fold or leave in front.
      const segKey = typeof payload.segKey === 'string' ? payload.segKey : undefined;
      const last = sess.messages.length - 1;
      const at = !idle ? sess.messages.findLastIndex((m) => m.role === 'assistant' && m.isStreaming)
        : aside !== null && sess.messages[last]?.id === aside ? last : -1;
      const existing = sess.messages[at];
      if (existing?.role === 'assistant' && existing.segKey === segKey) {
        // Replaced, not written to: the transcript is painted at the user's refresh rate.
        sess.messages = sess.messages.with(at, { ...existing, content: existing.content + payload.content });
      } else {
        const mark = sess.point.mark();
        aside = idle ? mark.id : null;
        sess.messages = [
          ...endStreaming(sess.messages),
          {
            ...mark,
            role: 'assistant',
            content: payload.content,
            isStreaming: !idle,
            ...(segKey ? { segKey } : {})
          }
        ];
      }
    });
  });

  const unsubReasoning = lifecycle.on<{ sessionId: string; content: string }>('acp:reasoning', (payload) => {
    if (payload.sessionId !== sess.sessionId || sess.turnAbandoned) return;
    activity.noteActivity();
    // flushSync: streamed reasoning text mutated from a WS handler — paint live.
    flushSync(() => {
      kept.reasoningContent += payload.content;
    });
  });

  // B11: the daemon announces every turn's beginning, and its end on the idle; both carry the
  // whole turn state. Replayed ones (before `acp:attached`) wait for that baseline and drop as older.
  const unsubTurnBegan = lifecycle.on<{ sessionId: string; turnState?: unknown }>('acp:turnBegan', (payload) => {
    if (payload.sessionId !== sess.sessionId) return;
    const state = readTurnState(payload);
    if (state) agentTurns.apply(payload.sessionId, 'began', state);
    // Live, whoever sends the prompt says so first. Read back, this is where the working time of the turn begins.
    if (lifecycle.replaying) sess.isProcessing = true;
  });

  const unsubIdle = lifecycle.on<{ sessionId: string; turnState?: unknown }>('acp:idle', (payload) => {
    if (payload.sessionId !== sess.sessionId) return;
    const turn = readTurnState(payload);
    if (turn) agentTurns.apply(payload.sessionId, 'ended', turn);
    // A stopped turn the agent has now ended itself: nothing of it is left to ignore.
    sess.endAbandonedTurn();
    // The turn is over: an answer from it can no longer fail in a way worth re-asking.
    kept.answeredPermissions = [];
    // flushSync: finalizes streaming state + status from a WS handler — paint now.
    flushSync(() => {
      sess.isProcessing = false;
      // Nothing the finished turn asked can be answered now.
      kept.pendingPermission = null;
      // The turn is over, so any outstanding block is over with it. A stale flag would
      // otherwise suppress the silence warning for the whole of the NEXT turn.
      activity.noteUserResponded();
      kept.reasoningContent = '';
      sess.updateStatus(sess.isConnected ? 'Ready' : 'Disconnected', sess.lastResponse);
      sess.messages = endTurn(sess.messages, sess.point.at);
    });
  });
  
  // The daemon's prompt queue changed (design §6.1). `sent` is the prompt it just handed to the agent:
  // shown here as the user's message, the same moment a typed one would be.
  const unsubQueue = lifecycle.on<{ sessionId: string; queue?: unknown; sent?: unknown }>('acp:queue', (payload) => {
    if (payload.sessionId !== sess.sessionId) return;
    const announced = applyQueueNotification(kept.queueState, payload);
    const sent = lifecycle.replaying ? null : announced;
    if (sent) {
      sess.beginTurn();
      kept.plan.answered(sent.text);
      sess.messages = [...sess.messages, { ...sess.point.mark(), id: sent.id, role: 'user', content: sent.text }];
      sess.isProcessing = true;
      sess.updateStatus('Thinking...', sess.lastResponse);
    }
    // Mutated from a WS handler: paint now (rule flush-sync — mutate first, then an empty flushSync).
    flushSync();
  });

  // A turn's work fold, reduced by the daemon (design §4.6): while it runs, on every call that starts or
  // changes; once more when it ends. A running one replayed is stale — acp:attached states the current one.
  const unsubTurnFold = lifecycle.on<{ sessionId: string; fold?: unknown }>('acp:turnFold', (payload) => {
    if (payload.sessionId !== sess.sessionId) return;
    const fold = parseTurnFold(payload.fold);
    if (!fold || (fold.state === 'running' && (lifecycle.replaying || sess.turnAbandoned))) return;
    sess.applyTurnFold(fold);
    // The turn's last snapshot, sent before its idle: the answer it cut off says so too.
    if (fold.state === 'stopped') sess.messages = interruptTurn(sess.messages, sess.point.at);
    // Mutated from a WS handler: paint now (rule flush-sync — mutate first, then an empty flushSync).
    flushSync();
  });

  // What a call printed or changed, once it is over: shown under its row.
  const unsubCallResult = lifecycle.on<{ sessionId: string }>('acp:callResult', (payload) => {
    if (payload.sessionId !== sess.sessionId) return;
    const read = readCallResult(payload);
    if (!read) return;
    if (read.result.plan) read.result.plan.text = linksFromProject(read.result.plan.text, chatPlaces.get(sess.sessionId)?.cwd ?? sess.agentCwd);
    kept.results.add(read.id, read.result);
    if (lifecycle.replaying) kept.plan.hold();
    if (read.result.plan && !sess.turnAbandoned) kept.plan.handedOver(read.id, read.result.plan);
    flushSync();
  });

  // A question with its answer stays in the chat. Both are in the record, one behind the other.
  const unsubAsked = lifecycle.on<{ sessionId: string; request?: unknown }>('acp:permissionRequest', (payload) => {
    if (payload.sessionId !== sess.sessionId || typeof payload.request !== 'string') return;
    try {
      const request = JSON.parse(payload.request) as { requestId?: unknown; kind?: unknown; elicitation?: unknown };
      const question = readElicitation(request);
      if (question && typeof request.requestId === 'string') kept.questions.set(request.requestId, question);
    } catch { /* said in the chat by who shows the request (acp-prompts) */ }
  });
  const unsubAnswered = lifecycle.on<{ sessionId: string; requestId?: string; cancelled?: boolean; answer?: { action?: unknown; content?: unknown } | null }>('acp:permissionResolved', (payload) => {
    if (payload.sessionId !== sess.sessionId || !payload.requestId) return;
    const question = kept.questions.get(payload.requestId);
    kept.questions.delete(payload.requestId);
    if (!question) return;
    sess.messages = [...endStreaming(sess.messages), { ...sess.point.mark(), ...questionEntry(payload.requestId, question, payload.answer ?? null) }];
    flushSync();
  });

  // One of the agent's terminals started or ended (live, or replayed by an attach: its history is
  // what lets a block whose command ended while nobody watched say how it ended).
  const unsubTerminal = lifecycle.on<{ sessionId: string; terminalId?: string }>('acp:terminal', (payload) => {
    if (payload.sessionId !== sess.sessionId) return;
    // flushSync: $state mutated in a WS handler — paint now.
    flushSync(() => terminals.apply(payload));
  });

  // D9: the daemon decided the agent is signed out (AcpSignIn) and named what to run. Replayed or
  // live alike — a signed-out session stays signed out, so the card is as true after a reload.
  const unsubSignedOut = lifecycle.on<{ sessionId: string }>('acp:signedOut', (payload) => {
    if (payload.sessionId !== sess.sessionId) return;
    const signIn = readSignIn(payload);
    if (!signIn) return;
    // flushSync: the card and status are $state mutated from a WS handler — paint now.
    flushSync(() => {
      kept.signedOut = signIn;
      sess.isProcessing = false;
      sess.updateStatus(SIGNED_OUT, sess.lastResponse);
    });
  });

  const unsubConfigOptions = lifecycle.on<{ sessionId: string; options: AcpConfigOption[]; skipsQuestions?: string | null }>(
    'acp:configOptions',
    (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // flushSync: the picker is built from $state mutated in a WS handler — paint now.
      flushSync(() => {
        kept.configOptions = payload.options ?? [];
        kept.skipsQuestions = typeof payload.skipsQuestions === 'string' ? payload.skipsQuestions : null;
      });
    }
  );

  // Every session/update, raw. This is where a running tool call's status and streamed content
  // arrive — the information a spinner alone cannot convey.
  const unsubUpdate = lifecycle.on<{ sessionId: string; kind: string; update: Record<string, unknown> }>(
    'acp:update',
    (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      const continuesUserMessage = lastUpdateWasUserChunk;
      lastUpdateWasUserChunk = payload.kind === 'user_message_chunk';
      // The user's side of the conversation: replayed by the agent on session/load, and by the
      // host's transcript on a reattach. History, so it says nothing about a turn — but it ends
      // the reply before it, or every turn's reply ran into one message with no prompts between.
      if (payload.kind === 'user_message_chunk') {
        const text = userChunkText(payload.update);
        if (!text) return;
        activity.noteActivity();
        // flushSync: transcript mutated from a WS handler — paint now.
        flushSync(() => {
          kept.plan.answered(text);
          sess.messages = withUserChunk(sess.messages, text, continuesUserMessage, sess.point);
        });
        return;
      }
      // The agent's own account of the context window and the session's cost (ACP
      // `usage_update`): the stats strip's numbers, never a sign of work.
      if (payload.kind === 'usage_update') {
        recordAcpUsage(sess, payload.update ?? {});
        flushSync();
        return;
      }
      // One turn's token counts, from the agent's session/prompt result (the daemon forwards it
      // under this name: AcpService.TurnUsageKind). Added to the stats strip's totals.
      if (payload.kind === '_turn_usage') {
        recordAcpTurnUsage(sess, payload.update ?? {});
        flushSync();
        return;
      }
      // The agent compacting its context: one line in the transcript, started and then settled
      // (chat-compaction.ts). Not a sign of a turn — an agent may compact between turns.
      if (payload.kind === 'compaction_update') {
        const report = readAcpCompaction(payload.update ?? {});
        if (report) flushSync(() => noteCompaction(sess, report));
        return;
      }
      // The summary itself is the agent's working memory, not part of the conversation.
      if (payload.kind === 'compaction_summary_chunk') return;
      // A stopped turn's tool calls and text are dropped; the agent describing itself is not.
      if (sess.turnAbandoned && TURN_UPDATE_KINDS.has(payload.kind)) return;
      // Streamed tool output is output: the session's own silence clock (what the state ring
      // reads) advances with it, or a minute-long command shows "No output for a while" beside
      // a panel visibly printing its output.
      sess.noteActivity();
      // flushSync: activity state mutated from a WS handler — paint now.
      flushSync(() => {
        // Only a TURN's updates mean the agent is working. A real agent also reports its
        // available commands, current mode and config options right after session/new, with
        // no turn running and therefore no idle to follow — treating those as "processing"
        // left a freshly opened chat on "Waiting for response..." with a stalled ring, for
        // good. The mock sends nothing at startup, which is why only real agents showed it.
        if (TURN_UPDATE_KINDS.has(payload.kind) && !betweenTurns()) sess.isProcessing = true;
        activity.apply(payload.kind, payload.update ?? {});
      });
    }
  );

  /*
   * The same chat on the user's phone (acp.watch): its prompt shows here as the user's message, and a question it
   * answered is put away here. Only a prompt with a promptId came from another window's composer: this chat's own
   * prompts carry none, and it has already shown them. One from the daemon's queue carries its queuedId, and is
   * shown here when the acp:queue that names it went out before this chat was attached.
   */
  const unsubPrompted = lifecycle.on<{
    sessionId: string; content?: string; promptId?: string | null; queuedId?: string | null
  }>('acp:prompted', (payload) => {
    const id = payload.promptId || payload.queuedId;
    if (payload.sessionId !== sess.sessionId || typeof payload.content !== 'string') return;
    kept.plan.answered(payload.content);
    if (!id || sess.messages.some((m) => m.id === id)) {
      const placed = withPlace(sess.messages, payload.content, sess.point);
      if (placed !== sess.messages) flushSync(() => { sess.messages = placed; });
      return;
    }
    flushSync(() => {
      sess.isProcessing = true;
      sess.updateStatus('Thinking...', sess.lastResponse);
      sess.messages = [...sess.messages, {
        ...sess.point.mark(), id, role: 'user' as const, content: payload.content!
      }];
    });
  });

  const unsubToolStart = lifecycle.on<{ sessionId: string; toolCallId?: string; toolName: string; args: string }>('acp:toolStart', (payload) => {
    if (payload.sessionId !== sess.sessionId) return;
    sess.stats.recordToolStart(payload.toolName, payload.toolCallId);
    if (sess.turnAbandoned) { flushSync(); return; }
    // flushSync: tool-activity status mutated from a WS handler — paint now.
    // The running call is shown by the turn's fold (the daemon's latest call), not a line of its own.
    flushSync(() => {
      sess.updateStatus(`Running ${payload.toolName}...`, sess.lastResponse);
    });
  });

  const unsubToolComplete = lifecycle.on<{ sessionId: string }>('acp:toolComplete', (payload) => {
    if (payload.sessionId !== sess.sessionId) return;
    sess.stats.recordToolEnd();
    if (sess.turnAbandoned) { flushSync(); return; }
    // flushSync: status mutated from a WS handler — paint now.
    flushSync(() => {
      sess.updateStatus('Responding...', sess.lastResponse);
    });
  });

  // The host could not write part of the chat to its record: said where it is missing.
  const unsubGap = lifecycle.on<{ sessionId: string; lost?: unknown; prompt?: unknown }>('acp:gap', (payload) => {
    if (payload.sessionId !== sess.sessionId) return;
    // A message that goes on behind the gap is not the one before it.
    if (!payload.prompt) sess.messages = endStreaming(sess.messages);
    systemNote(sess, gapNote(payload));
    flushSync();
  });

  return () => {
    unsubCallResult();
    unsubAsked();
    unsubAnswered();
    unsubGap();
    unsubDelta();
    unsubReasoning();
    unsubTurnBegan();
    unsubIdle();
    unsubQueue();
    unsubTurnFold();
    unsubTerminal();
    unsubSignedOut();
    unsubConfigOptions();
    unsubUpdate();
    unsubPrompted();
    unsubToolStart();
    unsubToolComplete();
  };
}

/** The chat's events, each handled with the place its host stamped on it. */
export function onRecord(sess: AiChatSession, host: Pick<AgentChatLifecycle, 'on' | 'replaying'>): Pick<AgentChatLifecycle, 'on' | 'replaying'> {
  return {
    get replaying() { return host.replaying; },
    on: <T>(type: string, handler: (payload: T) => void) => host.on<T>(type, (payload) => sess.reading(pointOfNotification(payload, host.replaying), () => handler(payload)))
  };
}

/** What the transcript says of a request the host approved at the chat's level. */
export function autoApprovedNote(payload: { title?: string | null; optionName?: string | null; level?: string; reason?: string | null; subject?: string | null }): string {
  const level = parseAcpPermission(payload.level);
  const what = payload.title?.trim() || 'a tool call';
  return payload.reason
    ? `Allowed by BeagleTerm: ${payload.reason} — ${payload.subject?.trim() || what}`
    : `Approved automatically (${level ? ACP_PERMISSION_WORDS[level].label : 'permission level'}): ${what}` + (payload.optionName ? ` — “${payload.optionName}”` : '');
}

/** The id a page is shown under: what the turn store holds of the chat itself is not touched by its past. */
const PAST = 'older-page';

/** Shows a page of the chat's record, one notification a line, that stands in front of what is there. */
export function showOlderAcp(lines: string[]): AiChatSession {
  const page = createPageSession();
  page.sessionId = PAST;
  const handlers = new Map<string, (payload: never) => void>();
  const past: Pick<AgentChatLifecycle, 'on' | 'replaying'> = {
    replaying: true,
    on: (type, handler) => { handlers.set(type, handler as (payload: never) => void); return () => handlers.delete(type); }
  };
  const unlisten = listenToAcpStream(page, past);
  const recorded = onRecord(page, past);
  recorded.on<Parameters<typeof autoApprovedNote>[0]>('acp:permissionAutoApproved', (p) => systemNote(page, autoApprovedNote(p)));
  recorded.on<{ error?: unknown }>('acp:error', (p) => { if (typeof p.error === 'string') systemNote(page, p.error); });
  try {
    for (const line of lines) {
      let said: { method?: unknown; params?: Record<string, unknown> };
      try { said = JSON.parse(line); } catch { continue; /* one bad line does not cost the page */ }
      if (typeof said?.method !== 'string' || !said.params) continue;
      handlers.get(said.method.replace('.', ':'))?.({ ...said.params, sessionId: PAST } as never);
    }
    page.messages = endTurn(page.messages);
  } finally {
    unlisten();
    agentTurns.forget(PAST);
  }
  return page;
}
