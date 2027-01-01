/**
 * The one owner of keyboard focus for the work surface. Contract: docs/features/focus.md.
 *
 * "Put the keyboard in this desktop's center" — the foreground process's input: a console's
 * command input, a terminal's xterm, an agent chat's composer — or, coming BACK to a desktop, the
 * element that last had focus on it (a pane, an inline terminal block, a chat, the editor).
 *
 * Every way back to a desktop asks here: the rail and its lenses (Inbox, Projects) opening an item,
 * a dock card's click (which undocks it), a desktop switch, an overlay or panel closing, Go To, the window
 * regaining focus. They used to each call the console's `focusInput()`, which is `display: none`
 * whenever a terminal or a chat is in front — so going back to an agent left focus on the body.
 *
 * A request is data, not a DOM call, because what it names is often not mounted yet: a chat is
 * moved into its pane after the foreground switch, and a docked terminal's block arrives only once
 * its session re-attaches. The desktop's Terminal serves requests for its own desktop
 * ({@link serveCenterFocus}): at once when it can, after mount, and again while the target is
 * missing, until it lands, the user moves focus elsewhere, or {@link CENTER_FOCUS_WAIT_MS} passes.
 *
 * Two kinds of asking, and the difference is the whole point:
 *  - {@link CenterFocus.request} — the USER did something that means "take me there" (a click, a
 *    shortcut, `bctl desktop focus`). It may move focus from wherever it is now.
 *  - {@link CenterFocus.offer} — something happened on its own (a command finished, a session came
 *    up, a pane closed, an interactive program exited). It lands only when focus is nowhere, or
 *    still inside the thing that ended. It never takes the keyboard from where the user is.
 * Things nobody asked for at all (an agent's chat, a consent question) go through
 * {@link CenterFocus.claimDialog}, which defers while the user is typing.
 *
 * It never steals: a request waits while a dialog holds the keyboard, and is dropped when focus has
 * moved since it was made to somewhere other than the body or the center (`focusMovedSince`).
 * Keys typed while a request is pending and focus is nowhere are held and typed into the target
 * when it lands, so a desktop switch or a terminal still binding never loses a keystroke.
 */
import { tick, untrack } from 'svelte';
import {
  canTakeFocus,
  centerRootOf,
  desktopOf,
  focusIsLost,
  focusMovedSince,
  isTypingTarget,
  modalOf,
  modalOpen,
  type CenterFocusSpec,
  findCenterTarget
} from '$lib/utils/center-focus';
import { describeFocusTarget, resolveFocusReturn, type FocusReturn } from '$lib/utils/focus-return';

export const CENTER_FOCUS_WAIT_MS = 10_000;
export const CENTER_FOCUS_RETRY_MS = 120;
/**
 * How long a submitted command may take to turn into a terminal and still be given the keyboard.
 * The backend can hold a route behind a running command for up to 30s.
 */
export const SPAWN_INTENT_MS = 45_000;
/** Keys held for a pending request: past this, the user is not typing ahead, something is wrong. */
export const TYPEAHEAD_MAX = 256;
/** Characters of pasted text held for a pending request; a paste that does not fit is not held. */
export const HELD_PASTE_MAX = 64 * 1024;
/** A quiet switch (a capture's) must follow its note at once; an older note is stale. */
export const QUIET_SWITCH_MS = 2_000;

export interface CenterFocusRequest {
  readonly seq: number;
  readonly desktopId: string;
  /** Where focus was when it was asked; focus that has moved on from here is the user's. */
  readonly origin: Element | null;
  /** What the wait is counted from: when it was asked, or while the front's session was last seen connecting. */
  at: number;
  /** Coming back to the desktop: the element that last had focus there, before its front's input. */
  readonly restore: boolean;
  /** Nobody asked (an {@link CenterFocus.offer}): a user's request is never replaced by one. */
  readonly auto: boolean;
  /** What to focus instead of what the front wants (a terminal that exited: the command input). */
  readonly spec: CenterFocusSpec | null;
}

export type CenterFocusAttempt = 'done' | 'wait' | 'dropped';

export interface CenterFocusDeps {
  now: () => number;
  doc: () => Document | null;
}

const defaultDeps: CenterFocusDeps = {
  now: () => Date.now(),
  doc: () => (typeof document === 'undefined' ? null : document)
};

export interface CenterFocusServer {
  desktopId: () => string | null | undefined;
  /** Whether this desktop is the one on screen: a hidden center cannot take focus. */
  isActive: () => boolean;
  root: () => Element | null | undefined;
  spec: () => CenterFocusSpec;
}

/**
 * Where typed-ahead keys go when their target lands. The command input and a chat composer are
 * plain text fields and need none; a terminal registers one, because xterm turns keys into program
 * input itself and a synthetic key event would not reach the program. `paste`: the text was pasted,
 * and the program is told so the way the terminal tells it (bracketed paste, line breaks).
 */
export type TypeSink = (data: string, paste?: boolean) => void;

/** What a key types, as a {@link TypeSink} takes it: text, `\r` for Enter, `\x7f` for Backspace. Null for any other key. */
export function typedData(event: Pick<KeyboardEvent, 'key' | 'ctrlKey' | 'altKey' | 'metaKey'> & { isComposing?: boolean }): string | null {
  if (event.ctrlKey || event.metaKey || event.altKey || event.isComposing) return null;
  if (event.key === 'Enter') return '\r';
  if (event.key === 'Backspace') return '\x7f';
  return event.key.length === 1 ? event.key : null;
}

/** Something typed or pasted while focus was nowhere, in the order it came. */
interface HeldInput {
  data: string;
  paste: boolean;
}

/**
 * Where the text typed after a submit lives. The command input renders the FOREGROUND process's
 * buffer, so once the new program becomes the foreground the field shows that (empty) buffer and
 * the typed text is only in the submitting process's state: read it there, not from the DOM.
 */
export interface SubmittedText {
  read(): string;
  clear(): void;
}

interface SpawnIntent {
  /** Which submit this is, counted from 1. */
  n: number;
  desktopId: string;
  origin: Element | null;
  /** When it was submitted; moves to the claim once a terminal has claimed it. */
  at: number;
  /** When it was submitted. */
  submittedAt: number;
  text: SubmittedText | null;
  /** The user has been in the program and left it: what they type now is their own. */
  over?: boolean;
}

/** The text typed since `intent`'s submit, taken (cleared where it was). */
function takeSubmitted(intent: SpawnIntent): string {
  if (intent.over) return '';
  // The submitting process's buffer is the source when it is known; the field only mirrors it
  // (and lags a take by a render), so reading the field after the buffer was taken handed the
  // same text over twice.
  if (intent.text) {
    const t = intent.text.read();
    if (t) intent.text.clear();
    return t;
  }
  const origin = intent.origin;
  if (!(origin instanceof HTMLTextAreaElement || origin instanceof HTMLInputElement) || !origin.value) return '';
  const text = origin.value;
  origin.value = '';
  origin.dispatchEvent(new Event('input', { bubbles: true }));
  return text;
}

/** The layers that open over a desktop's center and take the keyboard when the user opens them. */
export type OpenLayer = 'editor' | 'viewer' | 'database';

/** How long an opened layer may take to mount (the editor's module loads lazily) and still focus. */
export const OPEN_INTENT_MS = CENTER_FOCUS_WAIT_MS;

/** A user-started terminal's claim, carried from a block that unmounted to the one replacing it. */
export interface SpawnHandOver {
  claim: SpawnClaim;
  /** Keys typed into the old terminal before its process bound, not yet sent. */
  pending: string;
  /** Whether the old terminal held the keyboard when it went. */
  hadFocus: boolean;
}

/** A hand-over not adopted within this long is stale (a block closed, not one remounting). */
const SPAWN_HANDOVER_MS = 5_000;
/**
 * A block that redraws while its program starts is back within moments. One that comes back later was taken away (put
 * on the dock, hidden behind another tab): what the user typed meanwhile is theirs, not the program's.
 */
const SPAWN_REDRAW_MS = 1_000;
/** A claim's typed-ahead text is taken only this soon after it: later, input text is the user's own. */
export const SPAWN_SETTLE_MS = 10_000;

export interface SpawnClaim {
  /** Whether the new terminal takes the keyboard. */
  granted: boolean;
  /** What the user typed into the command input after submitting, for the program to receive. */
  typeahead: string;
  /**
   * Takes whatever the user has typed into the command input since the submit — call it again
   * when the terminal actually gets the keyboard, which can be after the claim: the block can
   * mount before its xterm accepts focus, and the keys typed meanwhile still go to the input.
   */
  takeTypeahead(): string;
}

/** giveToAttach's claim: granted, with no submit and so no typed-ahead keys behind it. */
const ATTACH_GRANT: SpawnClaim = Object.freeze({ granted: true, typeahead: '', takeTypeahead: () => '' });

export function createCenterFocus(deps: CenterFocusDeps = defaultDeps) {
  // Raw, never deep: `attempt` matches a request by identity (`current !== req`), and a deep
  // $state hands back a proxy, so every synchronous attempt (tryNow, a switch's first frame) was
  // 'dropped' and only the effect's retry — a frame later, keys lost — ever landed.
  let current = $state.raw<CenterFocusRequest | null>(null);
  let seq = 0;
  let lastActiveDesktop: string | null | undefined;
  /** Per desktop: what last had focus there. Element refs are data, never reactive state. */
  const memory = new Map<string, FocusReturn>();
  const servers = new Set<CenterFocusServer>();
  const sinks = new Map<Element, TypeSink>();
  /** Dialogs that appeared while the user was typing and so did not take focus. */
  const deferredDialogs = new Map<Element, HTMLElement>();
  /** The execution whose terminal the user asked for by name, while it is on its way ({@link request}). */
  const namedTerminal = (req: CenterFocusRequest | null): string | null =>
    req && !req.auto && req.spec?.kind === 'xterm' ? req.spec.executionId : null;
  let spawnIntent: SpawnIntent | null = null;
  let submits = 0;
  /**
   * The last submit, kept (unlike the intent, which a claim spends) until its typed-ahead text has
   * gone to a terminal or SPAWN_SETTLE_MS has passed. However the program's terminal ends up with
   * the keyboard — its own claim, the front changing to it, a pane focus — the text typed into the
   * command input since the submit was meant for it.
   */
  let lastSubmit: SpawnIntent | null = null;
  /** Per desktop: when its last command was submitted. Unlike `lastSubmit`, never ended. */
  const submittedOn = new Map<string, number>();
  /** How many times the user has asked for the keyboard somewhere ({@link request}): what typed-ahead keys compare. */
  let userAsked = 0;
  /** Terminals that existed at the last submit: none of them is the program it started. */
  let preexisting = new WeakSet<Element>();
  /** The terminal of the program `lastSubmit` started, once it has had the keyboard; its new one after a redraw. */
  let reached: Element | null = null;
  /**
   * The keys and pastes held for `current`. Whatever gives the awaited terminal or field the
   * keyboard, they go in at that moment (landHeld), so no later key is ahead of them.
   */
  let typeahead: HeldInput[] = [];
  /**
   * The desktop the held input is for. Usually `current`'s, but not only: when a submit's program takes the command
   * input away, focus falls to the body a moment before the owner's offer runs (an effect), and a key pressed then
   * belonged to nobody and was lost. Within SPAWN_SETTLE_MS of a submit it is held for that desktop.
   */
  let heldFor: string | null = null;

  /** Where a key pressed with focus nowhere is going: the pending request's desktop, else a fresh submit's. */
  function holdingFor(): string | null {
    if (current) return current.desktopId;
    if (lastSubmit && deps.now() - lastSubmit.at <= SPAWN_SETTLE_MS) return lastSubmit.desktopId;
    return null;
  }

  function hold(item: HeldInput, desktopId: string): void {
    if (heldFor !== desktopId) typeahead = [];
    heldFor = desktopId;
    typeahead.push(item);
  }
  /** Per `desktopId\u0000layer`: the user opened it; its component takes focus once, on mount. */
  const openIntents = new Map<string, { origin: Element | null; at: number }>();
  /** Bumped per user open, so a mounted layer re-checks (the same file opened again at a line). */
  let openSeq = $state(0);
  /** A switch about to happen for a capture (`window.show`), not for the user. */
  let quiet: { desktopId: string; at: number } | null = null;
  /** Per desktop: a granted spawn claim whose block unmounted before its terminal settled. */
  const handOvers = new Map<string, { key: string | null; at: number; state: SpawnHandOver }>();
  /** The submit a granted claim came from: a hand-over knows by it whose program its block shows. */
  const claimedFor = new WeakMap<SpawnClaim, SpawnIntent>();
  /** Per process a command in a shell started: the submit it came from ({@link SpawnIntent.n}, 0: none). Its block can mount again long after that. */
  const startedBy = new Map<string, number>();

  /**
   * Records a hand-over for the next block of process `key` on `desktopId`. Two for the SAME process
   * are one hand-over, never a replacement: undocking a terminal back into the main panel asks for
   * the keyboard (giveToAttach) in the click, and the tile's own block — which still holds the
   * claim it was started with — unmounts a moment later and hands THAT on (handOverSpawn) with
   * `hadFocus: false`, since focus was on the card's button. Replacing the first with the second
   * left the restored terminal without the keyboard it was asked for. So the focus is kept if
   * either had it, the real claim (with its typed-ahead keys) over the bare grant, and held keys
   * from both.
   */
  function handOver(desktopId: string, key: string | null, state: SpawnHandOver): void {
    const prev = handOvers.get(desktopId);
    const same = !!prev && key !== null && prev.key === key && deps.now() - prev.at <= SPAWN_HANDOVER_MS;
    handOvers.set(desktopId, {
      key,
      at: deps.now(),
      state: same
        ? {
            claim: state.claim === ATTACH_GRANT ? prev.state.claim : state.claim,
            pending: prev.state.pending + state.pending,
            hadFocus: prev.state.hadFocus || state.hadFocus
          }
        : state
    });
  }

  function lost(active: Element | null, doc: Document): boolean {
    return focusIsLost(active, doc);
  }

  function makeRequest(desktopId: string, restore: boolean, auto: boolean, spec: CenterFocusSpec | null = null): CenterFocusRequest {
    // Keys held for a request go to its desktop: a new request for another desktop drops them, one
    // for the same desktop (the switch back after a capture) keeps them.
    if (heldFor !== desktopId) typeahead = [];
    heldFor = desktopId;
    const req: CenterFocusRequest = {
      seq: ++seq,
      desktopId,
      origin: deps.doc()?.activeElement ?? null,
      at: deps.now(),
      restore,
      auto,
      spec
    };
    current = req;
    tryNow(req);
    return req;
  }

  /**
   * The user asked: take the keyboard there, from wherever it is. `executionId` names one terminal of a console that
   * shows several (the agent that asks): the keyboard goes there or nowhere. Until it is on screen what had the
   * keyboard gives it up, so the answer is held for the asking terminal instead of typed into another one.
   * `input` names the command input, also when a program in the console would take the keyboard.
   */
  function request(
    desktopId: string | null | undefined,
    opts: { restore?: boolean; executionId?: string; input?: boolean } = {}
  ): CenterFocusRequest | null {
    if (!desktopId) return null;
    userAsked++;
    const spec = opts.executionId ? ({ kind: 'xterm', executionId: opts.executionId } as const)
      : opts.input ? ({ kind: 'input' } as const) : null;
    const req = makeRequest(desktopId, opts.restore === true, false, spec);
    const active = deps.doc()?.activeElement;
    if (opts.executionId && current === req && active instanceof HTMLElement && !modalOf(active)) active.blur();
    return req;
  }

  /** The switch, or the window coming back, was part of the user's own ask for a terminal there: that ask stands. */
  function askedFor(desktopId: string): boolean {
    return namedTerminal(current) !== null && current?.desktopId === desktopId
      && deps.now() - current.at <= CENTER_FOCUS_WAIT_MS;
  }

  /**
   * Nobody asked: something ended or came up on its own. Lands only when focus is nowhere, or
   * inside `within` (the terminal that just exited), and never displaces a user's request.
   * `unlessTyping` widens "nowhere" to "not in anything the user types into": a session coming up
   * on the desktop the user just made may take focus from the button that made it, never from a
   * field, an editor or another terminal.
   */
  function offer(
    desktopId: string | null | undefined,
    opts: { within?: Element | null; restore?: boolean; unlessTyping?: boolean; spec?: CenterFocusSpec } = {}
  ): CenterFocusRequest | null {
    const doc = deps.doc();
    if (!desktopId || !doc) return null;
    if (current && !current.auto) return null;
    // A capture is showing this desktop for a moment; the user is not here (noteQuietSwitch).
    if (quiet && quiet.desktopId === desktopId && deps.now() - quiet.at < QUIET_SWITCH_MS) return null;
    const active = doc.activeElement;
    const inside = !!opts.within && !!active && opts.within.contains(active);
    const free = lost(active, doc) || (opts.unlessTyping === true && !isTypingTarget(active));
    if (!inside && !free) return null;
    if (modalOf(active)) return null;
    return makeRequest(desktopId, opts.restore === true, true, opts.spec ?? null);
  }

  function settle(req: CenterFocusRequest): void {
    if (current === req) {
      current = null;
      typeahead = [];
    }
  }

  function recall(desktopId: string): HTMLElement | null {
    const entry = memory.get(desktopId);
    if (!entry) return null;
    const el = resolveFocusReturn(entry);
    if (!canTakeFocus(el) || modalOf(el) || desktopOf(el) !== desktopId) return null;
    return el;
  }

  function isDeferred(dialog: Element): boolean {
    return deferredDialogs.has(dialog);
  }

  /**
   * One try at `req` against a center: `root` is the desktop's center element, `spec` what its
   * front wants focused.
   */
  function attempt(req: CenterFocusRequest, root: Element | null, frontSpec: CenterFocusSpec): CenterFocusAttempt {
    if (current !== req) return 'dropped';
    const spec = req.spec ?? frontSpec;
    const doc = deps.doc();
    // A session on its way is worth waiting for as long as it takes (a first connect to a remote host is most
    // of a minute): the wait is counted from when it is up, or has failed. Expiring here dropped the keys held.
    if (!req.auto && (spec.kind === 'input' || spec.kind === 'xterm') && spec.connecting) req.at = deps.now();
    if (!doc || deps.now() - req.at > CENTER_FOCUS_WAIT_MS) {
      settle(req);
      return 'dropped';
    }
    // A dialog first: focus inside one is the dialog's, not a sign the user went elsewhere. One
    // that appeared while the user typed and so never took focus does not hold anything up.
    if (modalOf(doc.activeElement) || modalOpen(doc, isDeferred)) return 'wait';
    const active = doc.activeElement;
    if (!lost(active, doc) && focusMovedSince(req.origin, active, root, doc)) {
      settle(req);
      return 'dropped';
    }
    const remembered = req.restore ? recall(req.desktopId) : null;
    if (!remembered && spec.kind === 'none') {
      settle(req);
      return 'dropped';
    }
    const target = remembered ?? findCenterTarget(root, spec);
    if (!target) return 'wait';
    if (doc.activeElement !== target) target.focus({ preventScroll: true });
    if (doc.activeElement !== target) return 'wait';
    // Usually empty by now: the focus above already put them in (landHeld, from focusin). Not where
    // focusin does not fire: a window that is itself without focus, or a target that had it already.
    if (current !== req) return 'done';
    const held = typeahead;
    settle(req);
    replayHeld(target, held);
    return 'done';
  }

  /** At once, when the desktop's center is already on screen: no frame in which a key is lost. */
  function tryNow(req: CenterFocusRequest): void {
    for (const server of servers) {
      const ok = untrack(() => server.desktopId() === req.desktopId && server.isActive());
      if (!ok) continue;
      untrack(() => attempt(req, server.root() ?? null, server.spec()));
      return;
    }
  }

  // --- Typed-ahead keys ------------------------------------------------------------------------

  function sinkFor(target: Element): TypeSink | null {
    for (let el: Element | null = target; el; el = el.parentElement) {
      const sink = sinks.get(el);
      if (sink) return sink;
    }
    return null;
  }

  /** Put held input into the element that took focus, in order: runs of keys together, each paste as one. */
  function replayHeld(target: HTMLElement, held: readonly HeldInput[]): void {
    let keys = '';
    const flushKeys = () => {
      if (keys) replay(target, keys);
      keys = '';
    };
    for (const item of held) {
      if (!item.paste) {
        keys += item.data;
        continue;
      }
      flushKeys();
      const sink = sinkFor(target);
      // A field takes a paste as text: its line breaks are not Enter presses.
      if (sink) sink(item.data, true);
      else insertText(target, item.data.replace(/\r\n?/g, '\n'));
    }
    flushKeys();
  }

  /** Type `data` (text, `\r` for Enter, `\x7f` for Backspace) into the element that took focus. */
  function replay(target: HTMLElement, data: string): void {
    const sink = sinkFor(target);
    if (sink) {
      sink(data);
      return;
    }
    const doc = target.ownerDocument;
    let text = '';
    const flushText = () => {
      if (!text) return;
      insertText(target, text);
      text = '';
    };
    for (const ch of data) {
      if (ch === '\r') {
        flushText();
        target.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', bubbles: true, cancelable: true }));
      } else if (ch === '\x7f') {
        flushText();
        if (target instanceof HTMLTextAreaElement || target instanceof HTMLInputElement) {
          const before = target.value;
          if (!doc.execCommand?.('delete') || target.value === before) {
            target.value = before.slice(0, -1);
            target.dispatchEvent(new Event('input', { bubbles: true }));
          }
        } else {
          doc.execCommand?.('delete');
        }
      } else {
        text += ch;
      }
    }
    flushText();
  }

  function insertText(target: HTMLElement, text: string): void {
    const doc = target.ownerDocument;
    // The browser's own insertion keeps the caret, the undo stack and the input event a bound
    // value listens for; a plain field assignment is the fallback where that is unavailable.
    const field = target instanceof HTMLTextAreaElement || target instanceof HTMLInputElement ? target : null;
    const before = field?.value;
    const inserted = doc.execCommand?.('insertText', false, text) === true;
    if (inserted && (!field || field.value !== before)) return;
    if (field) {
      const start = field.selectionStart ?? field.value.length;
      const end = field.selectionEnd ?? field.value.length;
      field.value = field.value.slice(0, start) + text + field.value.slice(end);
      field.selectionStart = field.selectionEnd = start + text.length;
      field.dispatchEvent(new Event('input', { bubbles: true }));
    }
  }

  /**
   * Window keydown, capture phase: a key pressed while a request is still on its way and focus is
   * nowhere (or on an element a switch just hid) is the user typing into where they are going.
   */
  function onKeyDown(event: KeyboardEvent): void {
    const desktopId = holdingFor();
    if (!desktopId || event.defaultPrevented) return;
    const doc = deps.doc();
    if (!doc || !lost(doc.activeElement, doc)) return;
    // In the gap after a submit only: never under a dialog, whose own keys these are.
    if (!current && modalOpen(doc, isDeferred)) return;
    const data = typedData(event);
    if (data === null || typeahead.length >= TYPEAHEAD_MAX) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    hold({ data, paste: false }, desktopId);
  }

  /** Window paste, capture phase: the same for text pasted while focus is nowhere. */
  function onPaste(event: ClipboardEvent): void {
    const desktopId = holdingFor();
    if (!desktopId || event.defaultPrevented) return;
    const doc = deps.doc();
    if (!doc || !lost(doc.activeElement, doc)) return;
    const data = event.clipboardData?.getData('text/plain') ?? '';
    const room = HELD_PASTE_MAX - typeahead.reduce((n, h) => n + (h.paste ? h.data.length : 0), 0);
    if (!data || data.length > room || typeahead.length >= TYPEAHEAD_MAX) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    hold({ data, paste: true }, desktopId);
  }

  /** Whether `target` is in a terminal that was not there at the last submit on `desktopId`. */
  function inNewProgram(target: HTMLElement, desktopId: string): boolean {
    const xterm = target.closest('.xterm');
    return !!xterm && lastSubmit?.desktopId === desktopId && !preexisting.has(xterm);
  }

  /** What `req` is waiting to focus, if it is on screen. */
  function targetOf(req: CenterFocusRequest): HTMLElement | null {
    const remembered = req.restore ? recall(req.desktopId) : null;
    if (remembered) return remembered;
    for (const server of servers) {
      if (untrack(() => server.desktopId() !== req.desktopId || !server.isActive())) continue;
      return untrack(() => findCenterTarget(server.root() ?? null, req.spec ?? server.spec()));
    }
    return null;
  }

  /**
   * The keyboard just landed in `target`. If that is what the pending request waits for, or the
   * program the user just started, the held input goes in now. A terminal focuses itself when it
   * claims the keyboard, up to CENTER_FOCUS_RETRY_MS before the owner's next try; until then every
   * key went straight to the program, ahead of the ones held before it.
   */
  function landHeld(target: HTMLElement, newProgram: boolean, awaited: boolean): void {
    const req = current;
    if (!newProgram && !(req && awaited)) return;
    const held = typeahead;
    typeahead = [];
    if (req && (awaited || req.auto)) settle(req);
    replayHeld(target, held);
  }

  /** Focus just entered a terminal on `desktopId`: hand it what was typed ahead since the submit. */
  function passSubmittedText(target: HTMLElement, desktopId: string): void {
    const s = lastSubmit;
    const xterm = target.closest('.xterm');
    if (!s || s.desktopId !== desktopId || !xterm || preexisting.has(xterm)) return;
    if (deps.now() - s.at > SPAWN_SETTLE_MS) {
      lastSubmit = null;
      return;
    }
    const text = takeSubmitted(s);
    if (!text) return;
    lastSubmit = null;
    replay(target, text);
  }

  /**
   * Focus just entered `target`. Once the new program has had the keyboard, a field the user goes to is one they
   * chose: a line typed there is not typing ahead, and going back to the program must not type it in. A block that
   * remounts while it starts is no such move: its terminal is gone by then.
   */
  function noteLeftProgram(target: HTMLElement, newProgram: boolean): void {
    if (newProgram) reached = target.closest('.xterm');
    else if (reached?.isConnected && isTypingTarget(target)) endSubmit();
  }

  /** Text typed from now on is not for the program of the last submit. */
  function endSubmit(): void {
    if (lastSubmit) lastSubmit.over = true;
    lastSubmit = null;
  }

  function noteAttached(el: Element): void {
    const xterm = el.querySelector('.xterm');
    if (xterm) preexisting.add(xterm);
  }

  /** Window focusin: remember, per desktop, what the user is in. */
  function onFocusIn(event: FocusEvent): void {
    const target = event.target;
    if (!(target instanceof HTMLElement)) return;
    const desktopId = desktopOf(target);
    if (!desktopId) return;
    // Both read before anything below changes them: the submit is spent by its text, and what is
    // remembered becomes this element.
    const newProgram = inNewProgram(target, desktopId);
    const awaited = current?.desktopId === desktopId && targetOf(current) === target;
    // The user is on the way to one named terminal: anything else that focuses itself meanwhile (a block that
    // re-attached, the field a dialog hands back to) would get the answer meant for it. A click ends the wait first.
    if (!awaited && namedTerminal(current) !== null && isTypingTarget(target) && !modalOf(target)) {
      target.blur();
      return;
    }
    noteLeftProgram(target, newProgram);
    // In the order it was typed: the command input's text, then what was held once that was gone.
    passSubmittedText(target, desktopId);
    if (current?.desktopId === desktopId || heldFor === desktopId) landHeld(target, newProgram, awaited);
    if (modalOf(target) || !canTakeFocus(target)) return;
    memory.set(desktopId, describeFocusTarget(target));
  }

  /** Window pointerdown: the user clicked something else on a desktop while a named terminal was on its way. */
  function onPointerDown(event: Event): void {
    const executionId = namedTerminal(current);
    const target = event.target;
    if (!current || executionId === null || !(target instanceof Element) || !desktopOf(target)) return;
    if (target.closest('[data-execution-id]')?.getAttribute('data-execution-id') !== executionId) settle(current);
  }

  return {
    get current() { return current; },
    /**
     * Counts the user's own asks for the keyboard (a session picked, a pane or desktop chosen, an overlay closed).
     * Text typed after one is for where the user went, never for an earlier submit (utils/typing-ahead.ts).
     */
    get userAskedSeq() { return userAsked; },
    request,
    offer,
    settle,
    attempt,

    /**
     * The active desktop changed (a tab, Ctrl+Tab, Ctrl+1..9, a reattach, Go To, a tab closing).
     * The new desktop takes the keyboard — where it last was there, else its front's input — when
     * focus was on a desktop (the one being left, now hidden) or nowhere. Focus in the rail
     * (arrowing through desktops) or a field outside the desktops stays where it is; an action
     * that also moves focus (opening a rail row) asks for itself.
     */
    noteActiveDesktop(desktopId: string | null): void {
      const prev = lastActiveDesktop;
      lastActiveDesktop = desktopId;
      if (prev === undefined || prev === desktopId || !desktopId) return;
      const doc = deps.doc();
      const active = doc?.activeElement ?? null;
      if (!doc) return;
      const hush = quiet;
      quiet = null;
      if (hush && hush.desktopId === desktopId && deps.now() - hush.at < QUIET_SWITCH_MS) {
        // Shown for a capture. The user's place is on the desktop being left: hold a request for
        // it (served when it is back on screen, keys typed meanwhile kept for it) instead of
        // moving the keyboard to a desktop the user did not ask for.
        if (prev && (lost(active, doc) || centerRootOf(active) || desktopOf(active))) makeRequest(prev, true, false);
        return;
      }
      if (askedFor(desktopId)) return;
      if (lost(active, doc) || centerRootOf(active) || desktopOf(active)) request(desktopId, { restore: true });
    },

    /**
     * The window got focus back (alt-tab). The browser restores a focused element by itself; when
     * there was none, the active desktop takes it back where it last was.
     */
    noteWindowFocus(desktopId: string | null): void {
      const doc = deps.doc();
      if (!doc || !desktopId || askedFor(desktopId)) return;
      if (lost(doc.activeElement, doc)) request(desktopId, { restore: true });
    },

    /** Where focus last was on `desktopId`, if that is still somewhere it can go. */
    recall,

    /** The next switch to `desktopId` is a capture's (`window.show`), not the user's. */
    noteQuietSwitch(desktopId: string): void {
      quiet = { desktopId, at: deps.now() };
    },

    /** Read by a layer's focus effect so it re-runs on each user open. */
    get openSeq() { return openSeq; },

    /**
     * A layer was opened on `desktopId`. By the user (`byUser`): its component takes the keyboard
     * when it mounts ({@link claimOpen}). Otherwise (a restore, an agent's `bctl editor open`)
     * it does not — and any user open still pending for that layer is forgotten.
     */
    noteOpen(desktopId: string | null | undefined, layer: OpenLayer, byUser = true): void {
      if (!desktopId) return;
      const key = `${desktopId}\u0000${layer}`;
      if (!byUser) {
        openIntents.delete(key);
        return;
      }
      openIntents.set(key, { origin: deps.doc()?.activeElement ?? null, at: deps.now() });
      openSeq++;
    },

    /**
     * A layer's component (`el` inside it) is ready to take the keyboard. Granted once per user
     * open, on a desktop on screen, unless the user has put focus somewhere else of their own since.
     */
    claimOpen(el: Element | null | undefined, layer: OpenLayer): boolean {
      const doc = deps.doc();
      const desktopId = desktopOf(el);
      if (!doc || !el || !desktopId) return false;
      const key = `${desktopId}\u0000${layer}`;
      const intent = openIntents.get(key);
      if (!intent) return false;
      openIntents.delete(key);
      if (deps.now() - intent.at > OPEN_INTENT_MS || focusIsLost(el, doc)) return false;
      const active = doc.activeElement;
      if (modalOf(active) && !el.contains(active)) return false;
      // Refused only when the user is now typing somewhere other than where they opened it from.
      return active === intent.origin || el.contains(active) || lost(active, doc) || !isTypingTarget(active);
    },

    /**
     * The user submitted a command on `desktopId`. If it turns into a terminal (vim, htop, ssh, a
     * pager), that terminal takes the keyboard — unless the user has moved on by the time it binds.
     */
    noteSubmit(desktopId: string | null | undefined, text: SubmittedText | null = null): void {
      if (!desktopId) return;
      endSubmit();
      const now = deps.now();
      spawnIntent = { n: ++submits, desktopId, origin: deps.doc()?.activeElement ?? null, at: now, submittedAt: now, text };
      lastSubmit = spawnIntent;
      submittedOn.set(desktopId, now);
      reached = null;
      preexisting = new WeakSet(deps.doc()?.querySelectorAll('.xterm') ?? []);
    },

    /**
     * Whether another command was submitted on `desktopId` after the one submitted at `at`: the user has gone on in the
     * command input, and what that earlier one opens comes up beside it, not in front of it.
     */
    submittedAfter: (desktopId: string, at: number): boolean => (submittedOn.get(desktopId) ?? 0) > at,

    /**
     * A terminal block (`el`) for a command just started. Granted once per submit, on the desktop
     * it was typed on, while that desktop is on screen and focus is still where the submit left it
     * (the command input) or nowhere. Whatever the user typed into the command input since the
     * submit is handed over: in a real terminal it would have been the program's input.
     */
    /**
     * A block holding a granted claim unmounted before its terminal settled — the execution was
     * re-keyed (`pending-…` → its id) or its output regrouped, and a new block for the SAME process
     * is about to mount. Keyed by that process when known. Without this the new block had no claim
     * (the submit was spent), the keys the old one held were dropped, and the text still in the
     * command input stayed there.
     */
    handOverSpawn(desktopId: string | null, key: string | null, state: SpawnHandOver): void {
      if (!desktopId) return;
      handOver(desktopId, key, state);
    },

    /**
     * The user asked to see a running terminal that is about to mount on `desktopId` as a block
     * attached to process `key` (a docked terminal put back into the main panel): it takes the
     * keyboard when it mounts, as a terminal the user just started does. An attached block takes
     * none on its own (claimSpawn), and this one was asked for. It is not the program a submit is
     * starting, so what is in the command input stays there.
     */
    giveToAttach(desktopId: string | null, key: string): void {
      if (!desktopId) return;
      if (lastSubmit?.desktopId === desktopId) endSubmit();
      handOver(desktopId, key, { claim: ATTACH_GRANT, pending: '', hadFocus: true });
    },

    /**
     * The block `el` shows a program that was running before it: a docked terminal put back, a restored one, a tab
     * opened again. No submit started it, so it never gets a line typed after one.
     */
    noteAttached,

    /** The hand-over for a block (`el`) mounting on `desktopId` for process `key`, once. */
    adoptSpawn(desktopId: string | null, key: string | null, el: Element | null = null): SpawnHandOver | null {
      if (!desktopId) return null;
      const h = handOvers.get(desktopId);
      if (!h) return null;
      if (deps.now() - h.at > SPAWN_HANDOVER_MS) {
        handOvers.delete(desktopId);
        return null;
      }
      if (h.key !== null && key !== null && h.key !== key) return null;
      // A block with no process yet, and a submit nobody claimed: it is that submit's program, not the one handed over.
      if (h.key !== null && key === null && spawnIntent?.desktopId === desktopId) return null;
      handOvers.delete(desktopId);
      // Another command was submitted since its own: this block's program is not the one that starts.
      if (lastSubmit && claimedFor.get(h.state.claim) !== lastSubmit) { if (el) noteAttached(el); }
      else if (deps.now() - h.at > SPAWN_REDRAW_MS) endSubmit();
      if (reached && !reached.isConnected) reached = el?.querySelector('.xterm') ?? reached;
      return h.state;
    },

    claimSpawn(el: Element, opts: { spawned?: boolean; key?: string | null; submittedAt?: number; untyped?: boolean } = {}): SpawnClaim {
      const none: SpawnClaim = { granted: false, typeahead: '', takeTypeahead: () => '' };
      const doc = deps.doc();
      if (!doc) return none;
      // Its command waited in the queue while a later one was submitted: the latest submit, and what is typed since, is not its own.
      // The same for a terminal no typed line opened (a pane's Split): the submit is still for the program it starts.
      const earlier = opts.untyped || (!!lastSubmit && opts.submittedAt !== undefined && opts.submittedAt < lastSubmit.submittedAt);
      if (earlier) noteAttached(el);
      if (opts.key) {
        const started = startedBy.get(opts.key);
        // Its own submit is over, or a later command was submitted: this program is not the one that starts.
        if (started !== undefined && started !== lastSubmit?.n) {
          noteAttached(el);
          return none;
        }
        startedBy.set(opts.key, started ?? (earlier ? 0 : spawnIntent?.n ?? 0));
      }
      const intent = earlier ? null : spawnIntent;
      if (!intent || desktopOf(el) !== intent.desktopId) {
        // No submit behind it. A block that SPAWNS its process is only ever made by the user (a
        // typed command, its "Start again" button, a task); with nothing to tie it to a submit it
        // may still take the keyboard from inside its own block (the button just clicked) or from
        // nowhere. An attached one with no submit behind it never does.
        if (!opts.spawned || focusIsLost(el, doc)) return none;
        const block = el.closest('[data-execution-id]');
        const active = doc.activeElement;
        const here = (!!block && !!active && block.contains(active)) || lost(active, doc);
        return here && !modalOf(active) ? { granted: true, typeahead: '', takeTypeahead: () => '' } : none;
      }
      if (deps.now() - intent.at > SPAWN_INTENT_MS) {
        spawnIntent = null;
        return none;
      }
      spawnIntent = null;
      if (focusIsLost(el, doc)) return none;
      const active = doc.activeElement;
      if (modalOf(active)) return none;
      const stayed = active === intent.origin || el.contains(active) || lost(active, doc);
      if (!stayed) return none;
      const origin = intent.origin;
      // The input's text since the submit, taken only while the keyboard is still there or has
      // just left it for this terminal — never from an input the user has gone back to type in.
      const claimedAt = deps.now();
      // The text window runs from the claim, not from the submit: a slow host's terminal can come long
      // after it, and its text must still go in at the focus, ahead of what is held.
      intent.at = claimedAt;
      lastSubmit = intent;
      const takeTypeahead = (): string => {
        if (deps.now() - claimedAt > SPAWN_SETTLE_MS) return '';
        const now = doc.activeElement;
        if (now !== origin && !el.contains(now) && !lost(now, doc)) return '';
        return takeSubmitted(intent);
      };
      const claim: SpawnClaim = { granted: true, typeahead: takeTypeahead(), takeTypeahead };
      claimedFor.set(claim, intent);
      return claim;
    },

    /**
     * An interactive program's terminal (`el`) ended: the keyboard goes back to its desktop's
     * front (the command input) if it was in that terminal, or nowhere.
     */
    handBack(el: Element): void {
      offer(desktopOf(el), { within: el, spec: { kind: 'input' } });
    },

    /**
     * A dialog that opened on its own (a consent question, a credential prompt, an agent's popup)
     * wants `target` focused. It gets it unless the user is typing somewhere — then it waits for
     * them to click it or press the jump-to-blocked shortcut ({@link takeDeferredDialog}), so a
     * keystroke meant for a terminal cannot answer it.
     */
    claimDialog(target: HTMLElement | null | undefined): boolean {
      const doc = deps.doc();
      if (!doc || !target || !target.isConnected) return false;
      const dialog = modalOf(target) ?? target.closest('[role="dialog"]') ?? target;
      const active = doc.activeElement;
      if (dialog.contains(active) || !isTypingTarget(active) || lost(active, doc)) {
        deferredDialogs.delete(dialog);
        target.focus({ preventScroll: true });
        return doc.activeElement === target;
      }
      deferredDialogs.set(dialog, target);
      return false;
    },

    /** The user asked to go to what is waiting for them: a dialog that deferred takes focus now. */
    takeDeferredDialog(): boolean {
      const doc = deps.doc();
      for (const [dialog, target] of deferredDialogs) {
        deferredDialogs.delete(dialog);
        if (!dialog.isConnected || !target.isConnected) continue;
        target.focus({ preventScroll: true });
        if (doc?.activeElement === target) return true;
      }
      return false;
    },

    /** A dialog closed: forget it was waiting. */
    releaseDialog(target: HTMLElement | null | undefined): void {
      if (!target) return;
      for (const [dialog, t] of deferredDialogs) if (t === target || dialog === target) deferredDialogs.delete(dialog);
    },

    /** A terminal (`el`, its `.xterm` host or an ancestor) types held keys into its program. */
    registerTypeSink(el: Element, sink: TypeSink): () => void {
      sinks.set(el, sink);
      return () => { if (sinks.get(el) === sink) sinks.delete(el); };
    },

    /**
     * Types `data` ({@link typedData}) into `target`, where the user was typing when the keys went astray (frame-focus.ts).
     * False when it cannot go in there: a field takes text only while it has the focus.
     */
    typeInto(target: HTMLElement, data: string): boolean {
      if (!target.isConnected || !isTypingTarget(target)) return false;
      if (!sinkFor(target) && deps.doc()?.activeElement !== target) return false;
      replay(target, data);
      return true;
    },

    /** Serve requests for one desktop's center: see {@link serveCenterFocus}. */
    addServer(server: CenterFocusServer): () => void {
      servers.add(server);
      return () => servers.delete(server);
    },

    /** The window listeners: focus memory and held keys. Returns the uninstall. */
    install(target: Pick<Window, 'addEventListener' | 'removeEventListener'> = window): () => void {
      target.addEventListener('focusin', onFocusIn as EventListener, true);
      target.addEventListener('keydown', onKeyDown as EventListener, true);
      target.addEventListener('paste', onPaste as EventListener, true);
      target.addEventListener('pointerdown', onPointerDown, true);
      return () => {
        target.removeEventListener('focusin', onFocusIn as EventListener, true);
        target.removeEventListener('keydown', onKeyDown as EventListener, true);
        target.removeEventListener('paste', onPaste as EventListener, true);
        target.removeEventListener('pointerdown', onPointerDown, true);
      };
    },

    /** Tests. */
    reset(): void {
      current = null;
      lastActiveDesktop = undefined;
      memory.clear();
      deferredDialogs.clear();
      spawnIntent = null;
      lastSubmit = null;
      submittedOn.clear();
      reached = null;
      typeahead = [];
      heldFor = null;
      openIntents.clear();
      handOvers.clear();
      quiet = null;
    }
  };
}

export type CenterFocus = ReturnType<typeof createCenterFocus>;

export const centerFocus = createCenterFocus();

/**
 * Serve requests for one desktop's center. Call from a component's script (it creates effects):
 *  - a request for this desktop is tried at once when made (the store calls back), then after the
 *    next tick and frame, then every {@link CENTER_FOCUS_RETRY_MS} until it lands or is dropped;
 *  - when what the front wants focused changes (a pane closed, a process docked, the first
 *    restore of the page) and focus is nowhere, the center offers itself — so the keyboard is
 *    never left on the body by something that removed the element holding it.
 */
export function serveCenterFocus(server: CenterFocusServer, store: CenterFocus = centerFocus): void {
  // Registered now, not in an effect: a request made before the next flush can be served at once.
  const unregister = store.addServer(server);
  $effect(() => unregister);

  $effect(() => {
    const req = store.current;
    if (!req || req.desktopId !== server.desktopId() || !server.isActive()) return;
    let stopped = false;
    let timer: ReturnType<typeof setTimeout> | null = null;
    let frame: number | null = null;
    const run = () => {
      if (stopped) return;
      const outcome = untrack(() => store.attempt(req, server.root() ?? null, server.spec()));
      if (outcome === 'wait') timer = setTimeout(run, CENTER_FOCUS_RETRY_MS);
    };
    void tick().then(() => {
      if (stopped) return;
      if (typeof requestAnimationFrame === 'function') frame = requestAnimationFrame(() => { frame = null; run(); });
      else run();
    });
    return () => {
      stopped = true;
      if (timer !== null) clearTimeout(timer);
      if (frame !== null && typeof cancelAnimationFrame === 'function') cancelAnimationFrame(frame);
    };
  });

  $effect(() => {
    // Tracked: the front's shape. Everything else is read untracked.
    const spec = server.spec();
    const active = server.isActive();
    const desktopId = server.desktopId();
    if (!active || !desktopId || spec.kind === 'none') return;
    untrack(() => store.offer(desktopId, { restore: true }));
  });
}
