/**
 * One open `/acp` chat on the phone: watches it (`chat:watch` — the conversation so far, then live, never an attach),
 * keeps the record (`chat-model.ts`), and acts in it as the user — a prompt (or one queued behind the running turn),
 * Stop, an answer to the agent's question, a setting. Each act goes to the daemon that owns the chat, which tells
 * every window that shows it: the desktop chat shows a prompt sent here and puts away a question answered here.
 */
import { flushSync } from 'svelte';
import { ownActs } from '$lib/utils/question-hold.svelte';
import type { MobileTransport } from './transport';
import {
  applyEvent,
  applyTerminal,
  askQuestion,
  createChat,
  enqueue,
  mustQueue,
  settleQuestion,
  showSent,
  takeNext,
  type ChatModel,
  type QueuedPrompt
} from './chat-model';
import { hostDidNotAnswer, notSentAway } from '$lib/stores/given-list.svelte';
import { hostLabelOf } from '$lib/utils/host-name';
import { chatRefusal, codeOf, type OpenChat } from './chats.svelte';

interface WatchReply {
  watchId?: string;
  agent?: string | null;
  droppedNotifications?: number;
}

interface EventPush {
  watchId?: string;
  chatId?: string;
  event?: unknown;
}

interface PromptReply {
  /** The host has this prompt from an earlier send whose reply was lost: no turn began for this one. */
  already?: boolean;
  /** With `already`: whether the agent is working now. */
  busy?: boolean;
}

/** Whether the question answered here still waits: nothing closed it, or the chat was read anew with it. */
function isOpenAfter(chat: ChatModel, requestId: string): boolean {
  return [chat.answering, chat.question, ...chat.questionsBehind].some((q) => q?.requestId === requestId);
}

export function createChatView(transport: Pick<MobileTransport, 'request' | 'on' | 'onLink'>, target: OpenChat) {
  let chat = $state<ChatModel>(createChat(target.chatId, target.agent));
  let watchId: string | null = null;
  let watchError = $state<string | null>(null);
  let actionError = $state<string | null>(null);
  let sending = $state(false);
  let stopping = $state(false);
  let stopped = false;
  let unsubs: (() => void)[] = [];
  /** Events of this chat that came before the watch's reply named its id (the web host orders them; the dev wire may not). */
  let early: EventPush[] = [];
  let now = $state(Date.now());
  let tick: ReturnType<typeof setInterval> | null = null;

  const routing = () => (target.via ? { sessionManagerId: target.via } : {});

  async function watch(): Promise<void> {
    watchError = null;
    early = [];
    const outcome = await transport.request<WatchReply>('chat:watch', { chatId: target.chatId, ...routing() });
    if (stopped) {
      if (outcome.ok && outcome.value.watchId) void unwatch(outcome.value.watchId);
      return;
    }
    if (!outcome.ok || !outcome.value.watchId) {
      watchError = outcome.ok ? 'The chat could not be shown.' : chatRefusal(codeOf(outcome.error), outcome.error.message);
      flushSync();
      return;
    }
    // A fresh record: the watch replays the whole conversation.
    const queue = chat.queue;
    chat = createChat(target.chatId, outcome.value.agent ?? target.agent);
    chat.queue = queue;
    chat.dropped = outcome.value.droppedNotifications ?? 0;
    watchId = outcome.value.watchId;
    const held = early.filter((e) => e.watchId === watchId);
    early = [];
    for (const e of held) applyEvent(chat, e.event);
    flushSync();
  }

  async function unwatch(id: string): Promise<void> {
    await transport.request('chat:unwatch', { watchId: id, ...routing() });
  }

  function onEvent(p: EventPush): void {
    if (!p || stopped) return;
    if (watchId === null) {
      if (p.chatId === target.chatId && early.length < 20_000) early.push(p);
      return;
    }
    if (p.watchId !== watchId) return;
    const wasReplaying = chat.replaying;
    applyEvent(chat, p.event);
    flushSync();
    if (!chat.replaying) void drain(wasReplaying);
  }

  /** Sends the next queued prompt when the agent is free for it. */
  async function drain(_justAttached = false): Promise<void> {
    if (sending) return;
    const next = takeNext(chat);
    if (!next) return;
    await sendPrompt(next);
  }

  async function sendPrompt(prompt: QueuedPrompt): Promise<boolean> {
    sending = true;
    actionError = null;
    showSent(chat, prompt);
    flushSync();
    const outcome = await transport.request<PromptReply>('chat:prompt', {
      chatId: target.chatId, content: prompt.text, promptId: prompt.promptId, ...routing()
    });
    sending = false;
    if (!outcome.ok) {
      // Not delivered, as far as is known here: the prompt goes back to the front of the queue, and the chat says why.
      // It keeps its id, by which the host knows one it has already (AgentSessionEntry.StartPromptOnce).
      chat.items = chat.items.filter((i) => i.id !== prompt.promptId);
      chat.queue.unshift(prompt);
      chat.busy = false;
      actionError = chatRefusal(codeOf(outcome.error), outcome.error.message);
      flushSync();
      return false;
    }
    if (outcome.value.already) {
      chat.busy = outcome.value.busy === true;
      flushSync();
      void drain();
      return true;
    }
    flushSync();
    return true;
  }

  return {
    get chat(): ChatModel {
      return chat;
    },
    get watchError(): string | null {
      return watchError;
    },
    get actionError(): string | null {
      return actionError;
    },
    get sending(): boolean {
      return sending;
    },
    get stopping(): boolean {
      return stopping;
    },
    get now(): number {
      return now;
    },
    /** Whether the chat takes a prompt from here (an ended or recovered chat does not). */
    get canPrompt(): boolean {
      return !chat.exited && !watchError;
    },

    start(): void {
      unsubs.push(
        transport.on<EventPush>('chat:event', onEvent),
        transport.onLink((link, reconnected) => {
          if (link === 'connected' && reconnected) {
            watchId = null;
            void watch();
          }
        })
      );
      tick = setInterval(() => (now = Date.now()), 5000);
      void watch();
    },

    stop(): void {
      stopped = true;
      for (const u of unsubs) u();
      unsubs = [];
      if (tick) clearInterval(tick);
      if (watchId) void unwatch(watchId);
      watchId = null;
    },

    /** A prompt: sent now when the agent is free, else queued behind the running turn. Resolves to false when refused. */
    async prompt(text: string): Promise<boolean> {
      const t = text.trim();
      if (!t || !this.canPrompt) return false;
      if (mustQueue(chat) || sending) {
        const ok = enqueue(chat, t);
        if (!ok) actionError = 'The queue is full. Wait for the agent, or remove a queued prompt.';
        flushSync();
        void drain();
        return ok;
      }
      const prompt: QueuedPrompt = { promptId: `prompt-${crypto.randomUUID()}`, text: t };
      // Refused, it waits at the front of the queue: it is the queue's then, not the box's as well.
      await sendPrompt(prompt);
      return true;
    },

    /** Prompts wait though the agent is free: the last one was refused. */
    get held(): boolean {
      return chat.queue.length > 0 && !chat.busy && !chat.question && !sending;
    },

    /** Sends the front of the queue again. */
    async sendHeld(): Promise<void> {
      await drain();
    },

    unqueue(promptId: string): void {
      chat.queue = chat.queue.filter((q) => q.promptId !== promptId);
      flushSync();
    },

    /** Stop: the running turn ends (the queue stays, and goes on when the agent is idle). */
    async cancel(): Promise<void> {
      stopping = true;
      actionError = null;
      flushSync();
      const outcome = await transport.request('chat:cancel', { chatId: target.chatId, ...routing() });
      stopping = false;
      if (!outcome.ok) actionError = chatRefusal(codeOf(outcome.error), outcome.error.message);
      flushSync();
    },

    /** Answers the open question: a permission option, a form (`answer`), or null to cancel it. */
    async answer(optionId: string | null, answer?: { action: string; content?: Record<string, unknown> }): Promise<void> {
      const q = chat.question;
      if (!q) return;
      ownActs.mark(q.requestId);
      settleQuestion(chat, q.requestId);
      chat.answering = q;
      chat.busy = true;
      flushSync();
      const outcome = await transport.request('chat:answer', {
        chatId: target.chatId,
        questionId: q.requestId,
        ...(answer ? { answer } : optionId ? { optionId } : {}),
        ...routing()
      });
      // Closed meanwhile (answered at a window, or the turn ended), or the chat was read anew without it: the refusal is
      // about a question nobody waits on, and must not come back over what the agent asks now.
      const open = isOpenAfter(chat, q.requestId);
      if (chat.answering?.requestId === q.requestId) chat.answering = null;
      if (!outcome.ok && open) {
        // Never kept for later, unlike an answer to a post: what the agent asks for may be another thing by then.
        ownActs.undo(q.requestId);
        askQuestion(chat, {
          ...q,
          failure: target.via && hostDidNotAnswer(outcome.error) ? notSentAway(hostLabelOf(target.via.replace(/^host:/, ''))) : chatRefusal(codeOf(outcome.error), outcome.error.message),
          ...(answer?.content ? { draft: answer.content } : {})
        });
        flushSync();
      }
    },

    async setOption(optionId: string, value: string): Promise<void> {
      actionError = null;
      const outcome = await transport.request('chat:setOption', { chatId: target.chatId, optionId, value, ...routing() });
      if (!outcome.ok) actionError = chatRefusal(codeOf(outcome.error), outcome.error.message);
      flushSync();
    },

    /** Reads the end of one of the agent's terminals into the chat; false when reading again will not help. */
    async readTerminal(terminalId: string): Promise<boolean> {
      const outcome = await transport.request<{ terminal?: unknown }>('chat:terminalRead', { chatId: target.chatId, terminalId, ...routing() });
      if (stopped) return false;
      if (!outcome.ok) {
        const code = codeOf(outcome.error);
        // Released since (its end is on its way as an event), an older daemon, or not allowed: the same next time.
        return code !== 'terminal-gone' && code !== 'too-old' && code !== 'forbidden';
      }
      applyTerminal(chat, outcome.value.terminal);
      flushSync();
      return true;
    },

    /** Stops a command the agent runs; resolves to what went wrong, or null. Its end arrives as an event. */
    async stopTerminal(terminalId: string): Promise<string | null> {
      const outcome = await transport.request('chat:terminalStop', { chatId: target.chatId, terminalId, ...routing() });
      return outcome.ok ? null : chatRefusal(codeOf(outcome.error), outcome.error.message);
    },

    dismissError(): void {
      actionError = null;
    }
  };
}

export type ChatView = ReturnType<typeof createChatView>;
