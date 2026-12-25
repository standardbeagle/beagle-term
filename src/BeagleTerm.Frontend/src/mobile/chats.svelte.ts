/**
 * The phone's `/acp` agent chats (the Agent chats scope): every host's chats as `chat:list` describes them, kept
 * fresh while the list or a chat is on screen, the one chat open now, and starting a chat in a project.
 *
 * Nothing is attached: the phone WATCHES a chat (`ChatView` → `chat:watch`), so the window that shows it keeps it and
 * both see the same conversation live. The daemon decides everything; this only asks and lists.
 */
import { flushSync } from 'svelte';
import type { MobileTransport } from './transport';
import { parseChatList, type ChatSummary } from './chat-model';

/** The device scope for agent chats (the web host's `DeviceGate.Chats`). */
export const CHATS_SCOPE = 'chats';
/** What the phone says when the scope is off. */
export const CHATS_OFF =
  'This phone may not open agent chats. Turn on “Agent chats” for it in BeagleTerm’s Settings, under Remote access.';
/** The agents a chat can be started with (`AgentChatHandler.StartableAgents`). */
export const CHAT_AGENTS = ['agy', 'opencode', 'codex', 'cursor', 'copilot'] as const;
export type ChatAgent = (typeof CHAT_AGENTS)[number];
export const CHAT_AGENT_LABEL: Record<ChatAgent, string> = {
  agy: 'Antigravity',
  opencode: 'opencode',
  codex: 'Codex',
  cursor: 'Cursor',
  copilot: 'Copilot'
};

/** How often the list is asked again while it is on screen. */
export const CHAT_LIST_INTERVAL_MS = 5000;

export interface OpenChat {
  chatId: string;
  via: string | null;
  agent: string | null;
  /** What its box starts with: written while the chat was being started. */
  draft?: string;
}

/** The server's refusal code (`chats`, `too-old`, `held`…) from the error reply, else the transport's own word. */
export function codeOf(error: { code?: unknown; payload?: unknown }): string | null {
  const p = error.payload;
  const code = p && typeof p === 'object' ? (p as { code?: unknown }).code : undefined;
  if (typeof code === 'string') return code;
  return typeof error.code === 'string' ? error.code : null;
}

/** A refusal in the phone's words. */
export function chatRefusal(code: string | null, message: string): string {
  switch (code) {
    case 'scope':
    case 'chats':
      return CHATS_OFF;
    case 'forbidden':
      return 'This phone may not do that. Turn on “Agent chats” for it in BeagleTerm’s Settings under Remote access (and “Start agents” to start one).';
    case 'limit':
      return 'Too many chats and terminals are open on this phone. Close one, then try again.';
    case 'agents':
      return 'Starting an agent needs “Start agents” for this phone, in BeagleTerm’s Settings under Remote access.';
    case 'too-old':
      return message;
    case 'no-folder':
      return 'That project has no folder on its computer to start the agent in.';
    case 'not-found':
      return 'That chat is gone.';
    default:
      return message;
  }
}

export function createMobileChats(
  transport: Pick<MobileTransport, 'request'>,
  /** The routing ids to list (null: this computer), from the inbox's hosts. */
  routes: () => readonly (string | null)[],
  /** What is on the screen now (`MobileInboxOptions.where`). */
  whereNow?: () => string
) {
  let byRoute = $state<Record<string, ChatSummary[]>>({});
  let errors = $state<Record<string, string>>({});
  let listed = $state(false);
  let opened = $state<OpenChat | null>(null);
  let timer: ReturnType<typeof setInterval> | null = null;
  let users = 0;
  let stopped = false;

  const keyOf = (via: string | null) => via ?? '';
  const where = whereNow ?? (() => opened?.chatId ?? '');

  async function listRoute(via: string | null): Promise<void> {
    const outcome = await transport.request<unknown>('chat:list', via ? { sessionManagerId: via } : {});
    if (stopped) return;
    const key = keyOf(via);
    if (outcome.ok) {
      byRoute = { ...byRoute, [key]: parseChatList(outcome.value, via) };
      if (errors[key]) {
        const { [key]: _gone, ...rest } = errors;
        errors = rest;
      }
    } else {
      errors = { ...errors, [key]: chatRefusal(codeOf(outcome.error), outcome.error.message) };
    }
  }

  async function refresh(): Promise<void> {
    const list = [...new Set(routes())];
    const keep = new Set(list.map(keyOf));
    await Promise.all(list.map((via) => listRoute(via)));
    if (stopped) return;
    // A host that went away takes its chats with it.
    for (const k of Object.keys(byRoute)) if (!keep.has(k)) delete byRoute[k];
    listed = true;
    flushSync();
  }

  return {
    get chats(): ChatSummary[] {
      return Object.values(byRoute).flat();
    },
    /** One refusal per host that answered with one (an old computer, the scope off). */
    get errors(): string[] {
      return [...new Set(Object.values(errors))];
    },
    get listed(): boolean {
      return listed;
    },
    get opened(): OpenChat | null {
      return opened;
    },
    refresh,
    /** The list is on screen: asked now, and again every few seconds until `release`. */
    hold(): () => void {
      users++;
      void refresh();
      timer ??= setInterval(() => void refresh(), CHAT_LIST_INTERVAL_MS);
      let released = false;
      return () => {
        if (released) return;
        released = true;
        if (--users <= 0 && timer) {
          clearInterval(timer);
          timer = null;
        }
      };
    },
    open(chat: OpenChat): void {
      opened = { ...chat };
    },
    close(): void {
      opened = null;
      void refresh();
    },
    /** The chats of one project on one host. */
    forProject(projectKey: string, via: string | null): ChatSummary[] {
      return (byRoute[keyOf(via)] ?? []).filter((c) => c.place?.projectKey === projectKey);
    },
    /**
     * A new chat with `agent` in the project's folder on its host (`chat:start`; Start agents and Agent chats). Opens
     * it, with what was written since (`rest`) in its box. Resolves to a refusal, or null.
     */
    async start(project: { key: string; via: string | null }, agent: ChatAgent, prompt: string, rest?: () => string): Promise<string | null> {
      const before = where();
      const outcome = await transport.request<{ chatId?: string }>('chat:start', {
        project: project.key,
        agent,
        ...(prompt.trim() ? { prompt: prompt.trim() } : {}),
        ...(project.via ? { sessionManagerId: project.via } : {})
      }, { timeoutMs: 60_000 });
      if (!outcome.ok) return chatRefusal(codeOf(outcome.error), outcome.error.message);
      if (!outcome.value.chatId) return 'Your computer did not start the chat.';
      // Only while the user is where they asked from: whatever they opened meanwhile stays in front.
      if (where() === before) opened = { chatId: outcome.value.chatId, via: project.via, agent, draft: rest?.() ?? '' };
      void refresh();
      return null;
    },
    /** An ended chat started again over its conversation (`chat:resume`). Opens the new one. */
    async resume(chat: OpenChat): Promise<string | null> {
      const before = where();
      const outcome = await transport.request<{ chatId?: string }>('chat:resume', {
        chatId: chat.chatId,
        ...(chat.via ? { sessionManagerId: chat.via } : {})
      }, { timeoutMs: 60_000 });
      if (!outcome.ok) return chatRefusal(codeOf(outcome.error), outcome.error.message);
      if (!outcome.value.chatId) return 'Your computer did not start the chat.';
      if (where() === before) opened = { chatId: outcome.value.chatId, via: chat.via, agent: chat.agent };
      void refresh();
      return null;
    },
    stop(): void {
      stopped = true;
      if (timer) clearInterval(timer);
      timer = null;
    }
  };
}

export type MobileChats = ReturnType<typeof createMobileChats>;
