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
import type { RpcError } from '$lib/stores/rpc';
import type { MobileTransport } from './transport';
import { applyWatchEvent, keysToBase64, quickAnswers, refusalText, type QuickAnswer, type ScreenState } from './screen-model';
import { phoneTyping, type TypedOutcome } from './typed-keys.svelte';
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
  /** Refused because another window holds the terminal: "type anyway" resends with this holder named. */
  holderClientId?: string | null;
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

interface SendReply {
  /** Typed into a terminal the computer's window holds, under this session's earlier "Type anyway". */
  typedWhileHeld?: boolean | null;
  status?: string | null;
  reason?: string | null;
  submitted?: boolean | null;
  holderClientId?: string | null;
}

/** The backend's error reply, when the failure was one (a refusal's `code`, `holderClientId`). */
function payloadOf(error: RpcError): Record<string, unknown> | undefined {
  const p = error.payload;
  return p && typeof p === 'object' ? (p as Record<string, unknown>) : undefined;
}

/** The server's refusal code (`secret-prompt`, `held`, …), else the transport's own failure word. */
function codeOf(error: RpcError): string {
  const code = payloadOf(error)?.code;
  return typeof code === 'string' ? code : error.code;
}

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
  /** The last send, kept so "type anyway" can repeat it with the holder named. */
  let lastSend: ((force: string) => Promise<boolean>) | null = null;
  /** The line it was, when it was one (`compose`). */
  let lastLine: string | null = null;
  /** The answer that refused them: keys typed behind a line are refused with it, by the same one. */
  let lastRefusal: TypedOutcome | null = null;

  /** "Type anyway" repeats what the refusal on show is about, whatever was refused before it. */
  function repeats(again: (holder: string) => Promise<boolean>, line: string | null, refusal: TypedOutcome | null = null): void {
    [lastSend, lastLine, lastRefusal] = [again, line, refusal];
  }

  const routing = (): Record<string, unknown> =>
    target.sessionManagerId ? { sessionManagerId: target.sessionManagerId } : {};

  function draw(event: WatchEventPush['event']): void {
    screen = applyWatchEvent(screen, event);
    typing.saw(screen && (screen.lines[screen.cursor.row] ?? '').padEnd(screen.cursor.col).slice(0, screen.cursor.col));
  }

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
    for (const e of early) if (e.watchId === watchId) draw(e.event);
    early = [];
    flushSync();
  }

  async function unwatchId(id: string): Promise<void> {
    await transport.request('screen:unwatch', { watchId: id, ...routing() });
  }

  /** A typing request: an agent's terminal is respond's; a plain shell takes the Full terminal scope's. */
  const inputType = (): 'screen:input' | 'screen:inputAny' =>
    !target.agent && scopes.includes('terminal') ? 'screen:inputAny' : 'screen:input';

  const typing = phoneTyping(transport, initial.processId);
  typing.route = () => ({ type: inputType(), payload: routing() });

  const isStopped = (): boolean => screen?.state === 'suspended';

  function setStatus(next: SendStatus | null): void {
    status = next;
    flushSync();
  }

  function refused(code: string | null | undefined, message: string | undefined, data?: Record<string, unknown>): void {
    const holder = typeof data?.holderClientId === 'string' ? data.holderClientId : null;
    setStatus({
      kind: 'refused',
      text: refusalText(code, message),
      holderClientId: code === 'held' ? holder : null,
      whileStopped: code === 'program-stopped'
    });
  }

  /** Types `bytes` at the terminal; resolves to whether the server took them (else `status` says why not). */
  async function keys(bytes: string, line: string | null = null): Promise<boolean> {
    return typed(typing.type(bytes), line);
  }

  /** Whether the keys are out of the user's hands: with the terminal, or waiting in the queue, whose note says so. */
  async function typed(going: Promise<TypedOutcome>, line: string | null): Promise<boolean> {
    setStatus({ kind: 'sending', text: 'Sending…' });
    const outcome = await going;
    if (outcome.kind === 'refused') {
      // Refused with a line, it goes with that line, which is then no longer the box's to send.
      const whole = line ?? (outcome === lastRefusal ? lastLine : null);
      repeats((holder) => typed(typing.force(holder), whole), whole, outcome);
      refused(outcome.code, outcome.message, outcome.data);
      return false;
    }
    setStatus(outcome.kind === 'sent' ? { kind: 'sent', text: sentText(outcome.whileHeld) } : null);
    return true;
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
        const outcome = await transport.request<SendReply>(inputType(), {
          processId: target.processId,
          data: keysToBase64(batch),
          ...routing()
        });
        if (!outcome.ok) {
          scrollPending = [];
          repeats((holder) => forceDrag(batch, holder), null);
          refused(codeOf(outcome.error), outcome.error.message, payloadOf(outcome.error));
          return;
        }
        // A refusal shown earlier is answered by a scroll that went in.
        if (status?.kind === 'refused') setStatus(null);
      }
    } finally {
      scrollSending = false;
    }
  }

  /** "Type anyway" for a drag: the drag alone, whatever else is kept or was refused. */
  async function forceDrag(batch: string, holder: string): Promise<boolean> {
    const outcome = await transport.request<SendReply>(inputType(), {
      processId: target.processId, data: keysToBase64(batch), ...routing(), force: holder
    });
    if (outcome.ok) setStatus({ kind: 'sent', text: sentText(outcome.value?.typedWhileHeld) });
    else {
      repeats((by) => forceDrag(batch, by), null);
      refused(codeOf(outcome.error), outcome.error.message, payloadOf(outcome.error));
    }
    return outcome.ok;
  }

  /**
   * "Sent.", saying so when it went into a terminal the computer's window has open: the web host remembers the
   * session's "Type anyway" for that terminal (asked once per terminal per sign-in, not per entry), and the window
   * still shows every key.
   */
  function sentText(whileHeld: boolean | null | undefined): string {
    return whileHeld ? 'Sent. Your computer’s window has it open too, and shows what you type.' : 'Sent.';
  }

  async function compose(text: string, force?: string): Promise<boolean> {
    const line = text.trim();
    if (!line) return false;
    // A plain shell (Full terminal only) has no agent prompt to wait for: the line and Enter, as keys.
    if (!target.agent) {
      if (!scopes.includes('terminal')) {
        refused('not-an-agent', undefined);
        return false;
      }
      // Its own answer, not `status`: a drag refused meanwhile would say the line was not taken, and it would be typed twice.
      return keys(line + '\r', text);
    }
    composing = true;
    setStatus({ kind: 'sending', text: 'Sending…' });
    const outcome = await transport.request<SendReply>(
      'msg:send',
      { processId: target.processId, text: line, ...routing(), ...(force ? { force } : {}) },
      // Typed now, whatever the agent is doing (a busy TUI queues it itself); the reply waits for its Enter to be confirmed.
      { timeoutMs: 120_000 }
    );
    composing = false;
    const again = (by: string) => compose(text, by);
    if (!outcome.ok) {
      repeats(again, text);
      refused(codeOf(outcome.error), outcome.error.message, payloadOf(outcome.error));
      return false;
    }
    const r = outcome.value;
    if (r.status === 'delivered' && r.reason === 'not-submitted') {
      setStatus({ kind: 'not-submitted', text: 'Typed, but its Enter did not take. Press Enter below.' });
      return true;
    }
    if (r.status === 'delivered') {
      setStatus({ kind: 'sent', text: sentText(r.typedWhileHeld) });
      return true;
    }
    repeats(again, text);
    setStatus({
      kind: 'refused',
      text: refusalText(r.reason, undefined),
      holderClientId: r.reason === 'held' ? (r.holderClientId ?? null) : null
    });
    return false;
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
      typing.saw(null);
      unsubs.push(
        transport.on<WatchEventPush>('screen:event', (p) => {
          if (p && watching) early.push(p);
          if (!p || p.watchId !== watchId || watchId === null) return;
          const wasStopped = isStopped();
          draw(p.event);
          if (wasStopped && !isStopped() && status?.whileStopped) status = null;
          if (screen?.exited) typing.ended();
          flushSync();
        }),
        transport.onLink((link, reconnected) => {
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
      await keys(a.keys);
    },
    keys,
    compose,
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

    /** The line "Type anyway" would repeat; null when it repeats keys or a drag. */
    get repeats(): string | null {
      return lastLine;
    },

    /** "Type anyway": repeat the refused send, naming the window that holds the terminal. Resolves to whether it was taken. */
    async typeAnyway(): Promise<boolean> {
      const holder = status?.holderClientId;
      if (!holder || !lastSend) return false;
      return lastSend(holder);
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
