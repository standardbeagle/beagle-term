/**
 * tests/Statewalk/models/window/chat-record-window.kdl against the real session, streams and page reader of both chat panels, over
 * the real message bus. This plays the host with its record, and the chat components as far as they call these. A state is only
 * said when both panels are in it.
 */
import { listenToAcpStream, showOlderAcp } from '$lib/stores/acp-stream';
import type { AgentChatLifecycle } from '$lib/stores/agent-chat-lifecycle';
import { createAiChatSession, type AiChatSession } from '$lib/stores/ai-chat.svelte';
import { addOlderPage, pageOpened, type ChatOnHost } from '$lib/stores/chat-history';
import type { ClaudeChatContext, ClaudeChatParts } from '$lib/stores/claude-process-link.svelte';
import { createClaudeStream } from '$lib/stores/claude-stream';
import { createClaudeOutputParser } from '$lib/utils/claude-pty';
import type { BackendMessage, Scenario, ScenarioHost } from './scenarios';

export const fixture = 'a-chat-read-back';

/** One thing said, as the host has it: its line in the record, and what is said of it live. */
interface Recorded { text: string; at: string; line: string; live: string }

/** A panel in one window. */
interface Panel { session: AiChatSession; hear(line: string, replaying: boolean): void; showOlder(lines: string[]): AiChatSession }

interface Chat {
  host: ChatOnHost;
  open(): Panel;
  record(text: string, at: string): Recorded;
  /** A page as `chat.history` sends it. */
  lines(of: Recorded[]): string[];
}

const nothing = () => {};

const claude: Chat = {
  host: { chat: 'claude', id: 'claude-1' },
  record(text, at) {
    const line = JSON.stringify({ type: 'user', message: { role: 'user', content: text }, uuid: `id-${text}`, timestamp: at, beagleterm_seed: true });
    return { text, at, line, live: line };
  },
  lines: (of) => of.map((r) => btoa(`${r.line}\n`)),
  open() {
    const session = createAiChatSession();
    session.sessionId = this.host.id;
    const link = { replaying: false, replaysIntoTurn: () => false, send: () => null, cliReady: nothing, turnEnded: nothing };
    const stream = createClaudeStream({ session } as unknown as ClaudeChatContext, {
      link,
      prompts: { permissionRequested: nothing, questionRequested: nothing, withdraw: nothing, callsEnded: nothing, turnEnded: nothing },
      controls: { runningModel: null, applyCliPermissionMode: nothing, answered: nothing, noteModel: nothing },
      recovery: { noteConversation: nothing }
    } as unknown as ClaudeChatParts);
    const parser = createClaudeOutputParser();
    return {
      session,
      showOlder: stream.showOlder,
      hear(line, replaying) {
        link.replaying = replaying;
        stream.parseOutputLines(parser, new TextEncoder().encode(`${line}\n`));
      }
    };
  }
};

const acp: Chat = {
  host: { chat: 'acp', id: 'acp-1' },
  record(text, at) {
    const entry = { id: `id-${text}`, at };
    return {
      text, at,
      line: JSON.stringify({ method: 'acp.update', params: { entry, sessionId: 'acp-1', kind: 'user_message_chunk', update: { content: { type: 'text', text } } } }),
      live: JSON.stringify({ method: 'acp.prompted', params: { entry, sessionId: 'acp-1', content: text } })
    };
  },
  lines: (of) => of.map((r) => r.line),
  open() {
    const session = createAiChatSession();
    session.sessionId = this.host.id;
    const handlers = new Map<string, (payload: never) => void>();
    const lifecycle = { replaying: false, on: (type: string, handler: (payload: never) => void) => { handlers.set(type, handler); return nothing; } };
    listenToAcpStream(session, lifecycle as unknown as AgentChatLifecycle);
    return {
      session,
      showOlder: showOlderAcp,
      hear(line, replaying) {
        lifecycle.replaying = replaying;
        const said = JSON.parse(line) as { method: string; params: object };
        // Between two prompts the agent ends its turn; else the second is a piece of the first.
        handlers.get('acp:turnBegan')?.({ sessionId: session.sessionId } as never);
        handlers.get(said.method.replace('.', ':'))?.(said.params as never);
      }
    };
  }
};

export function start({ link }: ScenarioHost): Scenario {
  let asked: BackendMessage[] = [];
  link.sent = (message) => {
    // The counts for the header are asked for too; this host has none.
    if (message.type === 'chat:history' && message.payload.totals !== true) asked.push(message);
  };
  const chats = [claude, acp].map((chat) => ({ chat, record: [] as Recorded[], panel: chat.open(), failed: null as string | null, waits: false }));
  type OpenChat = (typeof chats)[number];

  function say(text: string) {
    const at = new Date(Date.UTC(2026, 0, 1, 0, 0, Number(text.slice(1)))).toISOString();
    for (const c of chats) {
      const said = c.chat.record(text, at);
      c.record.push(said);
      // This window sent it: on screen at once, and on record when the host has it.
      c.panel.session.messages = [...c.panel.session.messages, { id: crypto.randomUUID(), role: 'user', content: text, timestamp: new Date() }];
      c.panel.hear(said.live, false);
    }
  }

  /** The newest page begins with the last thing said. */
  function reload() {
    for (const c of chats) {
      c.panel = c.chat.open();
      c.failed = null;
      c.waits = false;
      const page = c.record.slice(-1);
      pageOpened(c.panel.session, c.chat.host, { before: c.record.length > 1 ? 'p100' : undefined });
      for (const said of page) c.panel.hear(said.line, true);
    }
    // What was asked for before comes now, to a window that is gone.
    answerAll();
  }

  function ask(c: OpenChat) {
    const { panel } = c;
    c.failed = null;
    c.waits = true;
    void addOlderPage(panel.session, c.chat.host, panel.showOlder).then((why) => {
      if (c.panel !== panel) return;
      c.failed = why;
      c.waits = false;
    });
  }

  function answerAll(refuse = false) {
    const all = asked;
    asked = [];
    for (const { payload } of all) {
      const c = chats.find((x) => x.chat.host.chat === payload.chat)!;
      const { correlationId, chatId } = payload;
      if (refuse) link.deliver({ type: 'chat:history:error', payload: { correlationId, chatId, error: 'The record cannot be read.' } });
      else link.deliver({ type: 'chat:history:result', payload: { correlationId, chatId, page: { id: chatId, found: true, lines: c.chat.lines(c.record.slice(0, -1)), before: null } } });
    }
  }

  function shown(c: OpenChat, text: string): string {
    const { messages, olderBefore } = c.panel.session;
    const mine = messages.filter((m) => m.role === 'user' && m.content === text);
    const said = c.record.find((r) => r.text === text);
    if (!said) return mine.length ? 'shown, and never said' : 'Unsaid';
    if (!mine.length) return olderBefore !== null ? 'Older' : 'Dropped';
    if (mine.length > 1) return 'Doubled';
    if (mine[0].timestamp?.toISOString() !== said.at) return 'Redated';
    const order = messages.filter((m) => m.role === 'user').map((m) => m.content);
    return order.join() === [...order].sort().join() ? 'Shown' : 'Misplaced';
  }

  return {
    perform(action, instance) {
      switch (action) {
        case 'say': case 'sayNext': say(instance); return true;
        case 'scrollUp': for (const c of chats) ask(c); return true;
        case 'arrives': answerAll(); return true;
        case 'fails': answerAll(true); return true;
        case 'reloadShort': case 'reloadLong': reload(); return true;
        default: return false;
      }
    },
    observe(instance) {
      const states = chats.map((c) => {
        switch (instance) {
          case 'm1': case 'm2': return shown(c, instance);
          case 'p': return c.waits ? 'Asked' : c.failed ? 'Failed' : 'None';
          case 'w': return 'Open';
          default: throw new Error(`no instance '${instance}'`);
        }
      });
      return states[0] === states[1] ? states[0] : `/claude: ${states[0]}, /acp: ${states[1]}`;
    }
  };
}
