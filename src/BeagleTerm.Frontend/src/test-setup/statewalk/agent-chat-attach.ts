/**
 * tests/Statewalk/models/window/agent-chat-attach.kdl against the real lifecycle, over the real message bus. This plays the
 * host, and the chat component as AcpChat.svelte calls the lifecycle: its mount, its unmount, and its handlers for
 * `acp:created`, `acp:delta`, `acp:attached` and `acp:error`.
 */
import {
  createAgentChatLifecycle, watchCreateOn,
  type AgentChatAdapter, type AgentChatLifecycle, type PendingStart, type StartFailure
} from '$lib/stores/agent-chat-lifecycle';
import { interruptions } from '$lib/stores/interruptions.svelte';
import { send } from '$lib/stores/messages';
import type { Scenario, ScenarioHost } from './scenarios';

const SILENCE_MS = 20_000;
const OTHER_WINDOW = 'the-other-window';

interface Attach { correlationId: string; takeover?: string }

export const fixture = 'a-chat-taking-up-its-agent';

export function start({ link, passTime }: ScenarioHost): Scenario {
  const agentId = crypto.randomUUID();
  const attaches: Attach[] = [];
  /** All the agent said, as the host keeps it. */
  const transcript = ['the first line'];
  /** What the chat has put on screen. */
  const screen: string[] = [];
  let agent: 'Running' | 'Gone' | 'Ended' = 'Running';
  let recordForgotten = false;
  /** What the host answered while the chat was off screen: the chat shows it when it is back. */
  let answeredUnseen: string | null = null;
  let chat: 'Shown' | 'Hidden' | 'Closed' = 'Shown';
  /** What the ask was when the user closed the chat, or left it for another desktop. */
  let lastAsk = '';
  let first: 'Unanswered' | 'Replaced' | 'LetBy' = 'Unanswered';

  link.sent = ({ type, payload }) => {
    if (type === 'acp:attach') {
      attaches.push({ correlationId: String(payload.correlationId), takeover: payload.takeover as string | undefined });
    } else if (type === 'acp:close' && payload.sessionId === agentId && agent === 'Running') {
      agent = 'Ended';
    } else if (type === 'desktop:forgetAttachment' && payload.id === agentId) {
      recordForgotten = true;
    }
  };

  // What the chat's session keeps across mounts (AiChatSession).
  const session = { pendingStart: null as PendingStart | null, replacedAttempts: new Set<string>(), keepOnHost: false, agentMayRun: false, sessionId: null as string | null, correlationId: crypto.randomUUID() };

  const adapter: AgentChatAdapter = {
    label: 'the agent',
    what: 'agent chat',
    sessionManagerId: 'sm-1',
    createSilenceMs: SILENCE_MS,
    attachSilenceMs: SILENCE_MS,
    sendCreate() { throw new Error('this chat starts no agent'); },
    sendAttach(sessionId, takeover) {
      offer = null;
      send('acp:attach', { sessionId, correlationId: session.correlationId, ...(takeover ? { takeover } : {}) });
      return session.correlationId;
    },
    close(sessionId) { send('acp:close', { sessionId }); },
    forgetRecord(sessionId) { send('desktop:forgetAttachment', { id: sessionId }); },
    watchCreate: watchCreateOn({ created: 'acp:created', idField: 'sessionId', refusedOn: ['acp:error'] })
  };

  /** An error the chat showed while it had its agent. */
  let shownError = '';
  /** Shown again, the chat sent an attach although one is out or answered. */
  let askedTwice = false;
  /** What the chat offers: Retry after a silence, or what a refusal left it with. */
  let offer: (StartFailure & { silent?: true }) | null = null;
  let mounted: { lifecycle: AgentChatLifecycle; unmount: (closing: boolean) => void } | null = null;

  function mount() {
    const lifecycle = createAgentChatLifecycle(adapter, {
      onSilent(_kind, onRetry) { offer = { message: 'no answer', onRetry, silent: true }; },
      renewCorrelationId() { session.correlationId = crypto.randomUUID(); }
    }, session);
    const offs = [
      lifecycle.on<{ sessionId: string; correlationId?: string }>('acp:created', (payload) => {
        if (!lifecycle.bind(payload.correlationId, payload.sessionId)) return;
        offer = null;
        session.sessionId = payload.sessionId;
      }),
      lifecycle.on<{ sessionId: string; content: string }>('acp:delta', (payload) => {
        if (payload.sessionId === session.sessionId) screen.push(payload.content);
      }),
      lifecycle.on<{ sessionId: string }>('acp:attached', (payload) => {
        if (payload.sessionId === session.sessionId) lifecycle.endReplay();
      }),
      lifecycle.on<{ sessionId: string; correlationId?: string; error: string }>('acp:error', (payload) => {
        if (payload.sessionId !== agentId || lifecycle.refusesAnotherAttempt(payload.correlationId)) return;
        if (session.sessionId) shownError = payload.error;
        else offer = lifecycle.refuseAttach(payload);
      })
    ];
    mounted = {
      lifecycle,
      unmount(closing) {
        for (const off of offs) off();
        lifecycle.teardown(closing);
        offer = null;
        mounted = null;
      }
    };
    if (session.sessionId) lifecycle.adopt(session.sessionId);
    else if (!lifecycle.resumePending()) lifecycle.attach(agentId);
    lifecycle.deliverHeld();
  }

  mount();

  /** The host hands the agent over: the created, all the agent said, and the closing statement. */
  function handOver({ correlationId }: Attach) {
    link.deliver({ type: 'acp:created', payload: { sessionId: agentId, correlationId } });
    for (const content of transcript) link.deliver({ type: 'acp:delta', payload: { sessionId: agentId, content } });
    link.deliver({ type: 'acp:attached', payload: { sessionId: agentId, correlationId } });
  }

  function refuse({ correlationId }: Attach, code?: string) {
    link.deliver({
      type: 'acp:error',
      payload: {
        sessionId: agentId, correlationId, error: 'could not reattach',
        ...(code ? { code } : {}), ...(code === 'held-elsewhere' ? { holderClientId: OTHER_WINDOW } : {})
      }
    });
  }

  function accept(label: string, ready: boolean) {
    if (!offer || !ready) throw new Error(`the chat does not offer ${label}`);
    offer.onRetry();
  }

  function ask(): string {
    if (recordForgotten) return agent === 'Gone' ? 'NoSuchAgent' : 'RecordLost';
    if (!mounted) return answeredUnseen ?? lastAsk;
    if (askedTwice) return 'asked again when it was shown';
    if (session.sessionId) {
      if (shownError) return `Attached, but shows '${shownError}'`;
      return interruptions.entryFor(agentId) ? 'Attached, but reported as lost' : 'Attached';
    }
    if (offer?.silent) return 'Quiet';
    if (offer?.actionLabel === 'Take over') return 'HeldElsewhere';
    // The loss is also reported beside the chat, for a user who is not looking at it.
    if (offer) return interruptions.reasonFor(agentId) === 'unverified' ? 'Unsure' : 'an unreported failure';
    if (!mounted.lifecycle.starting) return 'GivenUp';
    return attaches.at(-1)?.takeover ? 'TakingOver' : 'Waiting';
  }

  function said(): string {
    const missing = transcript.some((line) => !screen.includes(line));
    if (new Set(screen).size !== screen.length) return 'Twice';
    if (screen.length === 0 && ask() !== 'Attached') return 'Nothing';
    if (missing) return mounted ? 'Missing' : 'Behind';
    return screen.join() === transcript.join() ? 'Whole' : 'out of order';
  }

  return {
    perform(action) {
      const current = attaches[attaches.length - 1];
      const unseen = action.endsWith('Unseen');
      switch (action) {
        case 'hide':
          lastAsk = ask();
          chat = 'Hidden';
          mounted!.unmount(false);
          return true;
        case 'show': {
          const asked = attaches.length;
          chat = 'Shown';
          answeredUnseen = null;
          mount();
          askedTwice = attaches.length > asked;
          return true;
        }
        case 'close':
        case 'closeRefused':
          lastAsk = ask();
          chat = 'Closed';
          mounted!.unmount(true);
          return true;
        case 'goesQuiet':
          passTime(SILENCE_MS + 1);
          return true;
        case 'retry':
          first = 'Replaced';
          accept('Retry', offer?.silent === true);
          return true;
        case 'askAgain':
          accept('Retry', !offer?.silent && !offer?.actionLabel);
          return true;
        case 'takeOver':
          accept('Take over', offer?.actionLabel === 'Take over');
          return true;
        case 'attaches':
        case 'attachesUnseen':
          // A takeover has to name the window it takes the agent from, or the host refuses it.
          if (attaches.some((a) => a.takeover) && current.takeover !== OTHER_WINDOW) refuse(current, 'held-elsewhere');
          else handOver(current);
          if (unseen) answeredUnseen = 'Attached';
          return true;
        case 'refusedHeld':
        case 'refusedHeldUnseen':
          refuse(current, 'held-elsewhere');
          if (unseen) answeredUnseen = 'HeldUnseen';
          return true;
        case 'refusedUnsure':
        case 'refusedUnsureUnseen':
          refuse(current);
          if (unseen) answeredUnseen = 'UnsureUnseen';
          return true;
        case 'refusedGone':
        case 'refusedGoneUnseen':
          agent = 'Gone';
          refuse(current, 'session-gone');
          if (unseen) answeredUnseen = 'GoneUnseen';
          return true;
        case 'firstAttachesLate':
          first = 'LetBy';
          handOver(attaches[0]);
          return true;
        case 'firstRefusedLate':
        case 'firstRefusedLateAttached':
          first = 'LetBy';
          refuse(attaches[0]);
          return true;
        case 'speaks':
        case 'speaksUnseen': {
          const content = `line ${transcript.length + 1}`;
          transcript.push(content);
          link.deliver({ type: 'acp:delta', payload: { sessionId: agentId, content } });
          return true;
        }
        default:
          return false;
      }
    },
    observe(instance) {
      switch (instance) {
        case 'chat': return chat;
        case 'ask': return ask();
        case 'first': return first;
        case 'said': return said();
        case 'agent': return agent;
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
