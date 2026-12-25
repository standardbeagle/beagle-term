/**
 * One terminal open on the phone (DESIGN.md "Mobile UI › Terminal view", W5): its screen, followed live, and the
 * phone's ways of answering it — quick answers, the key bar, the compose box.
 *
 * The screen is a WATCH (`screen:watch` → the daemon's `process.watch`): read-only by construction. It never
 * attaches the terminal, never claims it, never resizes it — the desktop keeps its cols×rows whatever the phone's
 * width. The watch is re-made after a reconnect (a socket that drops takes its watches with it) and ended when the
 * view closes.
 *
 * Input goes to the session server that owns the terminal (the request's `sessionManagerId`, the routing id its
 * activity came with) and is judged there: an agent's terminal takes the phone's keys and messages, a plain shell
 * only with the device's Full terminal scope; never a secret prompt; never beside an unsent line at the computer;
 * a terminal another window holds only when the user says "type anyway" (the holder named, so the desktop's window
 * still holds it and shows every key). Nothing here decides any of that; it shows what the server said.
 */
import { flushSync, untrack } from 'svelte';
import type { MobileTransport } from './transport';
import { applyWatchEvent, questionAsked, quickAnswers, refusalText, type QuickAnswer, type ScreenState } from './screen-model';
import { phoneTyping, type TypedOutcome } from './typed-keys.svelte';
import { acceptHeld, atPromptRequest, keysRequest, messageRequest, refusalCode as codeOf, refused, sendTyping, sent, type Asks, type HeldSend, type TypingOutcome, type TypingRequest } from './typing';
import { commandList, type CommandList } from './commands-model';

export interface TerminalTarget {
  processId: string;
  /**
   * The route to the daemon that owns it: a remote host's route id (`host:<connection key>`, W3-contract.md
   * §3.3.1 — the row's `via`), or null for this computer.
   */
  sessionManagerId: string | null;
  /** The agent the daemon found running in it, or null for a plain shell (or not known yet). */
  agent: string | null;
}

/** What became of the last thing the phone sent. */
export interface SendStatus {
  /** Never "queued": a line for a terminal goes in now (a busy TUI queues it itself); BeagleTerm queues chats only. */
  kind: 'sending' | 'sent' | 'not-submitted' | 'refused';
  text: string;
  /** Refused because another window holds the terminal: what "Type anyway" repeats (`typing.ts`). */
  held?: HeldSend | null;
  /** Said of a program Ctrl+Z has stopped: no longer so once it runs again, whoever resumed it. */
  whileStopped?: boolean;
}

interface WatchEventPush {
  watchId?: string;
  event?: unknown;
}

interface WatchReply {
  watchId?: string;
}

export type AtPrompt = 'waiting' | 'asks' | 'offline' | 'done';

/** The most drag notches held while a send is in flight; past it the oldest go. */
const SCROLL_BACKLOG = 40;

export interface TerminalViewOptions {
  /** The device's scopes (`GET /api/session`); `terminal` is Full terminal. */
  scopes?: readonly string[];
}

export function createTerminalView(transport: MobileTransport, initial: TerminalTarget, options: TerminalViewOptions = {}) {
  let target = $state<TerminalTarget>(initial);
  let screen = $state<ScreenState | null>(null);
  let watchError = $state<string | null>(null);
  let status = $state<SendStatus | null>(null);
  let scopes = $state<readonly string[]>(options.scopes ?? ['observe', 'respond']);
  let watchId: string | null = null;
  let watching = false;
  /** Events that came before the watch's reply named its id (the web host orders them; the dev wire may not). */
  let early: WatchEventPush[] = [];
  let stopped = false;
  let unsubs: Array<() => void> = [];
  /** The agent's slash commands (the `/` sheet), kept for this terminal and refreshed each time the sheet opens. */
  let commands = $state<CommandList | null>(null);
  let commandsError = $state<string | null>(null);
  let commandsLoading = $state(false);
  /** A message or a Resume is on its way: no key may overtake it. Keys themselves never lock the bar. */
  let composing = $state(false);

  const routing = (): Record<string, unknown> =>
    target.sessionManagerId ? { sessionManagerId: target.sessionManagerId } : {};

  async function watch(): Promise<void> {
    if (stopped || watching) return;
    watching = true;
    early = [];
    const outcome = await transport.request<WatchReply>('screen:watch', { processId: target.processId, ...routing() });
    watching = false;
    if (stopped) {
      // Closed while the watch was being made: end it at once.
      if (outcome.ok && outcome.value.watchId) void unwatchId(outcome.value.watchId);
      return;
    }
    if (!outcome.ok || !outcome.value.watchId) {
      watchError = outcome.ok ? 'The terminal could not be shown.' : refusalText(codeOf(outcome.error), outcome.error.message);
      flushSync();
      return;
    }
    watchId = outcome.value.watchId;
    watchError = null;
    for (const e of early) if (e.watchId === watchId) show(e.event);
    early = [];
    flushSync();
  }

  async function unwatchId(id: string): Promise<void> {
    await transport.request('screen:unwatch', { watchId: id, ...routing() });
  }

  /** A typing request: an agent's terminal is respond's; a plain shell takes the Full terminal scope's. */
  const anyShell = (): boolean => !target.agent && scopes.includes('terminal');

  /** The "Type anyway" on show is for a drag's notches: anything else refused takes its place, and it takes no other's. */
  let scrollOffered = false;

  const typing = phoneTyping(transport, initial.processId);
  let leave: (() => void) | null = null;
  typing.route = () => ({ type: anyShell() ? 'screen:inputAny' : 'screen:input', payload: routing() });

  const isStopped = (): boolean => screen?.state === 'suspended';

  function setStatus(next: SendStatus | null): void {
    scrollOffered = false;
    status = next;
    flushSync();
  }

  /** Shows what became of a send; resolves to whether the server took it (else `status` says why not). */
  function settle(outcome: TypingOutcome): boolean {
    const { kind, text, held, code } = outcome;
    if (kind === 'refused') setStatus({ kind, text, held, whileStopped: code === 'program-stopped' });
    // What waits is said by its own note.
    else setStatus(kind === 'waiting' ? null : { kind, text });
    return kind !== 'refused';
  }

  /** The link was lost and the new watch has not shown the screen yet: `screen` is how it was. */
  let stale = false;
  /** How often that happened. */
  let drops = 0;
  function show(event: unknown): void {
    screen = applyWatchEvent(screen, event);
    if ((event as { type?: unknown } | null)?.type === 'snapshot') stale = false;
    typing.saw(screen && (screen.lines[screen.cursor.row] ?? '').padEnd(screen.cursor.col).slice(0, screen.cursor.col));
  }

  /** What is typed now is meant for what the screen asks now, and must not go to the next question. */
  function meantForNow(): () => Asks {
    const asked = questionAsked(screen);
    const seen = drops;
    return () => {
      // Lost since. (A line sent while the screen is old already is the user's to judge, or a terminal that cannot be watched could never be typed into.)
      if (stale && drops !== seen) return 'unknown';
      // An ended program is the session server's to say.
      return screen?.exited || questionAsked(screen) === asked ? 'same' : 'changed';
    };
  }

  /** A message: it goes by itself, and no key may overtake it. */
  async function message(going: () => Promise<TypingOutcome>): Promise<boolean> {
    composing = true;
    setStatus({ kind: 'sending', text: 'Sending…' });
    const outcome = await going();
    composing = false;
    return settle(outcome);
  }

  /** What the last refusal of numbered keys kept. */
  let kept: { by: TypedOutcome; request: TypingRequest } | null = null;

  /** Two that one answer refused are kept together, so they are accepted together. */
  function together(a: TypingRequest, b: TypingRequest): TypingRequest {
    return {
      ...a,
      words: [a.words, b.words].filter(Boolean).join(' ') || undefined,
      stillAsked: async () => {
        const asks = (await a.stillAsked?.()) ?? 'same';
        return asks === 'same' ? ((await b.stillAsked?.()) ?? 'same') : asks;
      },
      onTyped: () => {
        a.onTyped?.();
        b.onTyped?.();
      },
      onUnknown: () => {
        a.onUnknown?.();
        b.onUnknown?.();
      }
    };
  }

  /** What became of keys in the queue. `onTyped` runs once they are out of the user's hands: with the terminal, or waiting there. */
  async function typed(going: Promise<TypedOutcome>, request: TypingRequest): Promise<TypingOutcome> {
    const outcome = await going;
    if (outcome.kind === 'refused') {
      if (outcome.unsure) request.onUnknown?.();
      const whole = kept?.by === outcome ? together(kept.request, request) : request;
      kept = { by: outcome, request: whole };
      const again: TypingRequest = { ...whole, repeat: (holder) => typed(typing.force(holder), whole) };
      return refused(again, outcome.code, outcome.message, outcome.data?.holderClientId);
    }
    request.onTyped?.();
    return outcome.kind === 'sent' ? sent(outcome.whileHeld) : { kind: 'waiting', text: '', held: null };
  }

  /**
   * Types `bytes` at the terminal; resolves to whether they are out of the user's hands. `onTyped` runs when they are,
   * also when that is only after "Type anyway".
   */
  async function keys(bytes: string, onTyped?: () => void, words?: string, onUnknown?: () => void): Promise<boolean> {
    const request = { ...keysRequest(target, bytes, anyShell()), words, onTyped, onUnknown, stillAsked: meantForNow() };
    setStatus({ kind: 'sending', text: 'Sending…' });
    return settle(await typed(typing.type(bytes), request));
  }

  /** A drag's notches not yet sent (`scroll`), and whether a send of them is in flight. */
  let scrollPending: string[] = [];
  let scrollSending = false;

  /**
   * A drag's bytes (wheel reports or arrows, `drag-scroll.ts`): sent quietly — no "Sending…", no "Sent.", the keys
   * stay enabled — and coalesced, so a fling is a few requests, not one per notch. Only a refusal is shown (with
   * "Type anyway" when the terminal is held, which repeats the refused batch). A backlog past
   * {@link SCROLL_BACKLOG} notches drops the oldest (whole notches, never part of one): a slow link is not worth a minute of scrolling after the finger stopped.
   */
  async function scroll(bytes: string): Promise<void> {
    scrollPending.push(bytes);
    if (scrollPending.length > SCROLL_BACKLOG) scrollPending.splice(0, scrollPending.length - SCROLL_BACKLOG);
    if (scrollSending) return;
    scrollSending = true;
    try {
      while (scrollPending.length) {
        const batch = scrollPending.join('');
        scrollPending = [];
        const outcome = await sendTyping(transport, keysRequest(target, batch, anyShell()));
        if (outcome.kind === 'refused') {
          scrollPending = [];
          // A line waiting for "Type anyway", or being typed, keeps its place: accepting must repeat what the user meant.
          if (status?.kind === 'sending' || (status?.held && !scrollOffered)) return;
          settle(outcome);
          scrollOffered = true;
          return;
        }
        // A refusal shown earlier is answered by a scroll that went in.
        if (status?.kind === 'refused' && (!status.held || scrollOffered)) setStatus(null);
      }
    } finally {
      scrollSending = false;
    }
  }

  /**
   * A line and its Enter. Resolves to whether it went in; `onTyped` runs when it does, also when that is only after
   * "Type anyway", so the box that holds the words keeps them until then.
   */
  async function compose(text: string, onTyped?: () => void, onUnknown?: () => void): Promise<boolean> {
    if (!text.trim()) return false;
    if (target.agent) {
      const request = { ...messageRequest(target, text.trim()), onTyped, onUnknown, stillAsked: meantForNow() };
      return message(() => sendTyping(transport, request));
    }
    // A space before a command keeps it out of the shell's history, so it is typed too.
    const line = text.trimEnd();
    // A plain shell (Full terminal only) has no agent prompt to wait for: the line and Enter, as keys.
    if (scopes.includes('terminal')) return keys(line + '\r', onTyped, line, onUnknown);
    setStatus({ kind: 'refused', text: refusalText('not-an-agent') });
    return false;
  }

  /**
   * The command this terminal was started for, typed only if its shell is at its prompt. `waiting`, or
   * `asks` when something asks first: nothing was typed and it can be tried again. `offline`: not even tried. `done`:
   * typed, or for the user to send (`status` says why).
   */
  async function typeAtPrompt(line: string, onTyped: () => void, onUnknown: () => void): Promise<AtPrompt> {
    if (target.agent || !scopes.includes('terminal')) return 'done';
    if (transport.linkStatus() !== 'connected') return 'offline';
    // Keys typed before it still wait: it must not overtake them.
    if (typing.queue.view().state !== 'idle') return 'waiting';
    // Its Enter has no number, so nothing else says that what the last key's answer proved is over.
    const unproven = () => {
      typing.queue.unproven();
      typing.changed();
    };
    unproven();
    let unknown = false;
    const outcome = await sendTyping(transport, { ...atPromptRequest(target, line), stillAsked: meantForNow(), onTyped,
      onUnknown: () => { unknown = true; onUnknown(); } });
    unproven();
    if (outcome.code === 'not-at-prompt') return 'waiting';
    if (outcome.code === 'question' || outcome.code === 'secret-prompt') return 'asks';
    if (unknown) setStatus({ kind: 'refused', text: 'No answer came, so it may have run. Look at the screen before you send it again.' });
    else settle(outcome);
    return 'done';
  }

  return {
    get screen(): ScreenState | null {
      return screen;
    },
    get watchError(): string | null {
      return watchError;
    },
    get status(): SendStatus | null {
      return status;
    },
    get answers(): QuickAnswer[] {
      return quickAnswers(screen);
    },
    /** Whether the phone may try to type here at all: an agent (respond), or a shell with Full terminal. */
    get canType(): boolean {
      return !!target.agent || scopes.includes('terminal');
    },
    get target(): TerminalTarget {
      return target;
    },
    /** The `/` sheet's list: the last one read (shown at once while a refresh runs), or null before the first. */
    get commands(): CommandList | null {
      return commands;
    },
    get commandsError(): string | null {
      return commandsError;
    },
    get commandsLoading(): boolean {
      return commandsLoading;
    },

    /**
     * Reads the agent's commands from the terminal's host (`screen:commands`): its common built-ins, then the
     * commands and skills its files define there. The previous list stays up while it runs, and stays on a failure.
     */
    async loadCommands(): Promise<void> {
      if (commandsLoading) return;
      commandsLoading = true;
      commandsError = null;
      flushSync();
      const outcome = await transport.request('screen:commands', { processId: target.processId, ...routing() });
      commandsLoading = false;
      if (outcome.ok) commands = commandList(outcome.value);
      else
        commandsError = codeOf(outcome.error) === 'too-old'
          ? 'BeagleTerm on that computer is too old to list commands. The common ones are not shown either; type them below.'
          : refusalText(codeOf(outcome.error), outcome.error.message);
      flushSync();
    },

    start(): void {
      leave ??= typing.opened();
      typing.saw(null);
      unsubs.push(
        transport.on<WatchEventPush>('screen:event', (p) => {
          if (p && watching) early.push(p);
          if (!p || p.watchId !== watchId || watchId === null) return;
          const wasStopped = isStopped();
          show(p.event);
          if (wasStopped && !isStopped() && status?.whileStopped) status = null;
          if (screen?.exited) typing.ended();
          flushSync();
        }),
        transport.onLink((link, reconnected) => {
          if (!stale && (link !== 'connected' || reconnected)) {
            stale = true;
            drops++;
          }
          // The socket that held the watch is gone, and the watch with it: make a new one.
          if (link === 'connected' && reconnected) {
            watchId = null;
            // The screen on show is an old one until then.
            typing.saw(null);
            void watch();
          }
        })
      );
      void watch();
    },

    stop(): void {
      stopped = true;
      for (const u of unsubs) u();
      unsubs = [];
      if (watchId) void unwatchId(watchId);
      watchId = null;
      typing.saw(null);
      leave?.();
      leave = null;
    },

    /** The device's scopes changed (re-read on open). */
    setScopes(next: readonly string[]): void {
      scopes = next;
      flushSync();
    },

    /** The terminal's agent as the inbox now knows it (a shell that started claude becomes an agent's). */
    setAgent(agent: string | null): void {
      // Called from the view's $effect: read untracked and write only on a change, or the effect re-runs itself
      // forever (effect_update_depth_exceeded, which also aborted the mount before the watch was made).
      const current = untrack(() => target);
      if (current.agent === agent) return;
      target = { ...current, agent };
    },

    async answer(a: QuickAnswer): Promise<void> {
      await keys(a.keys, undefined, a.label);
    },
    keys,
    compose,
    typeAtPrompt,
    scroll,

    /** Continues a program Ctrl+Z stopped (the screen's state is `suspended`); the watch says when it runs again. */
    async resume(): Promise<void> {
      composing = true;
      setStatus({ kind: 'sending', text: 'Resuming…' });
      const outcome = await transport.request<{ suspended?: boolean }>('screen:resume', {
        processId: target.processId,
        ...routing()
      });
      composing = false;
      // Resumed at the computer before the answer came: a Resume that did not take has nothing left to say.
      if (!isStopped() || (outcome.ok && !outcome.value.suspended)) setStatus(null);
      else
        setStatus({
          kind: 'refused',
          text: outcome.ok ? 'It is still paused. Try again.' : refusalText(codeOf(outcome.error), outcome.error.message),
          whileStopped: true
        });
    },

    /** "Type anyway": repeats the refused send, naming the window that holds the terminal. */
    async typeAnyway(): Promise<void> {
      const held = status?.held;
      if (!held) return;
      if (held.request.method === 'msg:send') return void (await message(() => acceptHeld(transport, held)));
      setStatus({ kind: 'sending', text: 'Sending…' });
      const outcome = await acceptHeld(transport, held);
      if (outcome.code === 'changed') typing.drop();
      settle(outcome);
    },

    /** Keys that have not arrived (typed-keys.svelte.ts). */
    typing,
    get busy(): boolean {
      return composing;
    },

    dismissStatus(): void {
      typing.drop();
      setStatus(null);
    }
  };
}

export type TerminalViewStore = ReturnType<typeof createTerminalView>;
