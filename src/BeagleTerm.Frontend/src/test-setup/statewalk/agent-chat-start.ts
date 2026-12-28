/**
 * tests/Statewalk/models/window/agent-chat-start.kdl against the real lifecycle, over the real message bus. This plays the
 * host, and the chat component as AcpChat.svelte calls the lifecycle: its mount, its unmount, and its handlers for
 * `acp:created` and `acp:error`.
 */
import {
  createAgentChatLifecycle, watchCreateOn,
  type AgentChatAdapter, type AgentChatLifecycle, type PendingStart
} from '$lib/stores/agent-chat-lifecycle';
import { send } from '$lib/stores/messages';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { contextRestored } from '$lib/utils/auto-resume';
import type { Scenario, ScenarioHost } from './scenarios';

const SILENCE_MS = 60_000;
const OLD_CHAT = 'old-chat';

interface Request {
  correlationId: string;
  answer: 'none' | 'refused' | 'agent';
  sessionId: string;
  /** The agent it started has the old conversation. */
  tookUp: boolean;
}

export const fixture = 'a-chat-asking-for-its-agent';

export function start({ link, passTime }: ScenarioHost): Scenario {
  const requests: Request[] = [];
  const closed = new Set<string>();
  const recorded = new Set<string>();
  /** What became of the old chat when the window closed it. */
  let oldClosed: 'Replaced' | 'Discarded' | 'Lost' | null = null;

  link.sent = ({ type, payload }) => {
    if (type === 'acp:create') {
      requests.push({
        correlationId: String(payload.correlationId), answer: 'none', sessionId: crypto.randomUUID(), tookUp: false
      });
    } else if (type === 'desktop:recordAttachment') {
      recorded.add(String(payload.id));
    } else if (type === 'acp:close') {
      const id = String(payload.sessionId);
      if (id === OLD_CHAT) {
        const taken = requests.some((r) => r.tookUp && !closed.has(r.sessionId));
        oldClosed = taken ? 'Replaced' : chat === 'Closed' ? 'Discarded' : 'Lost';
      }
      closed.add(id);
    }
  };

  // What the chat's session keeps across mounts (AiChatSession).
  const session = { pendingStart: null as PendingStart | null, replacedAttempts: new Set<string>(), keepOnHost: false, agentMayRun: false, sessionId: null as string | null, correlationId: crypto.randomUUID() };

  const adapter: AgentChatAdapter = {
    label: 'the agent',
    what: 'agent chat',
    createSilenceMs: SILENCE_MS,
    attachSilenceMs: SILENCE_MS,
    sendCreate() {
      send('acp:create', { correlationId: session.correlationId });
      return session.correlationId;
    },
    sendAttach() { throw new Error('this chat attaches to nothing'); },
    close(sessionId) { send('acp:close', { sessionId }); },
    forgetRecord() { throw new Error('nothing proved a session gone'); },
    watchCreate: watchCreateOn({ created: 'acp:created', idField: 'sessionId', refusedOn: ['acp:error', 'acp:exited'] }),
    recordUnmountedBinding(sessionId) { send('desktop:recordAttachment', { id: sessionId }); }
  };

  let chat: 'Shown' | 'Hidden' | 'Closed' = 'Shown';
  /** The deadline of the request in flight has passed. */
  let quiet = false;
  /** What the chat offers when its start went silent; null while it offers nothing. */
  let retry: (() => void) | null = null;
  let mounted: { lifecycle: AgentChatLifecycle; unmount: (closing: boolean) => void } | null = null;

  function mount() {
    const lifecycle = createAgentChatLifecycle(adapter, {
      onSilent(_kind, again) { retry = again; },
      renewCorrelationId() { session.correlationId = crypto.randomUUID(); }
    }, session);
    const bound = (sessionId: string) => {
      retry = null;
      session.sessionId = sessionId;
      send('desktop:recordAttachment', { id: sessionId });
    };
    const offs = [
      lifecycle.on<{ sessionId: string; correlationId?: string }>('acp:created', (payload) => {
        if (lifecycle.bind(payload.correlationId, payload.sessionId, contextRestored(payload) === false)) bound(payload.sessionId);
      }),
      lifecycle.on<{ correlationId?: string }>('acp:error', (payload) => {
        if (payload.correlationId !== session.correlationId) return;
        if (!session.sessionId) lifecycle.startFailed();
        retry = null;
      })
    ];
    lifecycle.setSuperseded(session.sessionId ? null : OLD_CHAT);
    if (session.sessionId) {
      lifecycle.adopt(session.sessionId);
    } else if (session.pendingStart?.kind === 'answered') {
      const sessionId = lifecycle.takeAnswered();
      if (sessionId) bound(sessionId);
    } else if (!lifecycle.resumePending()) {
      lifecycle.create();
    }
    lifecycle.deliverHeld();
    mounted = {
      lifecycle,
      unmount(closing) {
        for (const off of offs) off();
        lifecycle.teardown(closing);
        retry = null;
        mounted = null;
      }
    };
  }

  const toasts = () => notificationStore.notifications.filter((n) => n.title.startsWith('Could not confirm')).length;
  const toastsBefore = toasts();
  mount();

  function answer(request: Request, kind: string): boolean {
    const { correlationId, sessionId } = request;
    if (kind.startsWith('Refused')) {
      request.answer = 'refused';
      link.deliver({ type: 'acp:error', payload: { correlationId, error: 'no such agent' } });
      return true;
    }
    if (!/^(TakesUp|StartsAnew|StartsUnwanted)/.test(kind)) return false;
    request.answer = 'agent';
    request.tookUp = !kind.startsWith('StartsAnew');
    link.deliver({ type: 'acp:created', payload: { correlationId, sessionId, contextRestored: request.tookUp } });
    return true;
  }

  function agent(request: Request | undefined): string {
    if (!request) return 'Unasked';
    if (request.answer === 'none') return 'Asked';
    if (request.answer === 'refused') return 'Refused';
    if (closed.has(request.sessionId)) return 'Ended';
    const held = mounted ? mounted.lifecycle.boundSessionId === request.sessionId : chat === 'Hidden';
    return held && recorded.has(request.sessionId) ? 'Bound' : 'Adrift';
  }

  return {
    perform(action, instance) {
      const of = /^(first|second)(.+)$/.exec(action);
      if (of) return answer(requests[of[1] === 'first' ? 0 : 1], of[2]);
      switch (action) {
        case 'hide':
          chat = 'Hidden';
          mounted!.unmount(false);
          return true;
        case 'show':
          chat = 'Shown';
          quiet = false;
          mount();
          return true;
        case 'close':
          chat = 'Closed';
          mounted!.unmount(true);
          return true;
        case 'closedLongAgo':
          passTime(SILENCE_MS + 1);
          return true;
        case 'goesQuiet':
          quiet = true;
          passTime(SILENCE_MS + 1);
          return true;
        case 'retry': {
          quiet = false;
          const again = retry;
          retry = null;
          if (!again) throw new Error(`${instance}: the chat offers no Retry`);
          again();
          return true;
        }
        default:
          return false;
      }
    },
    observe(instance) {
      switch (instance) {
        case 'chat':
          return chat === 'Closed' && toasts() > toastsBefore ? 'ClosedUnsure' : chat;
        case 'wait':
          if (chat === 'Closed') return 'Over';
          if (mounted) return retry ? 'Quiet' : mounted.lifecycle.starting ? 'Waiting' : 'Over';
          return session.pendingStart?.kind !== 'create' ? 'Over' : quiet ? 'Quiet' : 'Waiting';
        case 'first':
          return agent(requests[0]);
        case 'second':
          return requests.length > 2 ? 'a third request was sent' : agent(requests[1]);
        case 'old': {
          if (oldClosed) return oldClosed;
          const live = requests.find((r) => r.answer === 'agent' && !(closed.has(r.sessionId) && r.tookUp));
          if (live && !live.tookUp) return 'LeftAlone';
          return live && session.pendingStart?.kind === 'answered' ? 'TakenUp' : 'Kept';
        }
        default:
          throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
