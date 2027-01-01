/**
 * Who has the keyboard when a page of a program's is on screen (`SurfaceFrame.svelte`; model
 * `tests/Statewalk/models/checked/frame-focus.kdl`).
 *
 * A page can take the focus by itself, and the browser lets it: what the user types for their terminal would go to the page. Here the
 * focus is in a page only after the user went there, by a press in it, by Tab or F6, or by the button before the frame. A page that
 * took it is shut (`inert`, frames of its own included) and the focus goes back to where it was. It can ask again, and is sent back at
 * once. A shut page takes no press either, so it opens as soon as the pointer moves over it, and the first press lands. A press that
 * still finds it shut (a finger has no pointer to announce it) leads in and is handed to the page, at the place it was made. It also opens
 * to the button and when it is scrolled. Until the window has acted, the page's document lets no key through (the bridge in public/frame.html);
 * that alone is not enough, since a frame inside the page has a document of its own. The bridge also sees to it that an ordinary page does
 * not get the focus while the user is elsewhere: its asking is not heard, and a dialog or a menu it opens, or a form it checks, moves no focus.
 *
 * A key typed in that instant is dropped by the bridge, which tells the window which one it was; it is typed where the user was
 * (`centerFocus.typeInto`), once and in order. The keys pressed after it come to the window by another way and could be there first, so
 * they are held until the page has said that it let go of the focus (`letGo`): nothing it dropped can come after that. A key that cannot be
 * given back (an arrow, one with Ctrl, one that came too late) is lost, and the page's place says so (`SurfaceFrame.svelte`).
 */
import { centerFocus, type CenterFocus } from '$lib/stores/center-focus.svelte';
import { typedData } from '$lib/stores/center-typing';
import { isTypingTarget } from '$lib/utils/center-focus';

/** How long after the key or the press the focus may arrive in the page: it is another process, and may be slow. */
export const ON_THE_WAY_MS = 500;
/** The page's word of a press can come after the focus it moved. Waited for only while the pointer is over the page, and the page is open. */
export const PRESS_WORD_MS = 100;
/** The browser tells nobody when the focus goes from one frame to another, or moves while the window is in the background. */
export const LOOK_EVERY_MS = 250;
/** A pointer that moves this soon after a key does not open a page: the hand is on the keyboard, and the page could take the next key. */
export const TYPING_MS = 300;
/** How long the user's keys wait for a busy page to say that it let go of the focus. */
export const LET_GO_MS = 500;
/** The page can still get a key this long after the window took the focus back: the browser moves it a little later. */
const ON_ITS_WAY_BACK_MS = 50;

type Tell = (allowed: boolean) => void;
/** A press the shut page did not get, at its own coordinates: where it began, and where it was let go. */
export interface HandedPress { fromX: number; fromY: number; x: number; y: number; shiftKey: boolean; ctrlKey: boolean; altKey: boolean; metaKey: boolean }
/** A key as the page's document tells of it. */
export type PressedKey = Pick<KeyboardEvent, 'key' | 'shiftKey' | 'ctrlKey' | 'altKey' | 'metaKey'>;
export interface Guarded {
  /** Lets the page's document take keys, or not. */
  tell: Tell;
  /** Gives it a press it was shut to. */
  hand: (press: HandedPress) => void;
  /** Asks it to say `n` (`letGo`) once it has the focus no more. */
  ask: (n: number) => void;
  /** A key of the user's reached nobody. */
  lost: () => void;
}
/** One time a page had the focus it took: what the user typed meanwhile, in the page and then in the window. */
interface Taking {
  frame: Element;
  inPage: string;
  since: string;
  /** The question put to the page when the focus went back; 0 before that. */
  asked: number;
  askedAt: number;
  over: boolean;
}

/** What a key types, if it can be given back. Shift+Enter is a new line in some fields and none in others: only the browser's own does it. */
const givenBack = (key: PressedKey & { isComposing?: boolean }) => (key.key === 'Enter' && key.shiftKey ? null : typedData(key));
const MODIFIERS = new Set(['Shift', 'Control', 'Alt', 'AltGraph', 'Meta', 'CapsLock']);

export class FrameFocus {
  #frames = new Map<Element, Guarded>();
  /** The frame the user is in. */
  #within: HTMLIFrameElement | null = null;
  /** What had the focus last, outside every frame. */
  #before: HTMLElement | null = null;
  #key: { event: KeyboardEvent; at: number } | null = null;
  #typedAt = -Infinity;
  #press: { frame: Element; at: number } | null = null;
  /** The user pressed outside every frame, on something that takes the focus away. */
  #pressedOut = 0;
  /** When the user last pressed outside every frame, on anything at all. */
  #pressedElsewhere = 0;
  /** The shut page the press now under way began on, and where: a drag that only ends there is not meant for it. */
  #pressOn: { frame: HTMLIFrameElement; x: number; y: number } | undefined;
  /** The page the user was in last: the app may put them back there. */
  #lastIn: HTMLIFrameElement | null = null;
  #sentBack: { frame: Element; at: number } | null = null;
  #waiting: ReturnType<typeof setTimeout> | undefined;
  #stop: (() => void) | null = null;
  /** The takings whose keys are not where they belong yet, the oldest first. */
  #takings: Taking[] = [];
  #questions = 0;
  /** When the user last went to another place: a key from before that was not meant for this one. */
  #movedAt = -Infinity;
  /** An Enter typed into a field comes by here as a key once more. */
  #typing = false;
  #late: ReturnType<typeof setTimeout> | undefined;
  /** Pages whose answer was not waited for, with the question: what they drop before it comes too late to be in order. */
  #owing = new Map<Element, number>();

  constructor(private readonly typist: Pick<CenterFocus, 'typeInto'> = centerFocus) {}

  guard(frame: HTMLIFrameElement, page: Guarded): () => void {
    this.#frames.set(frame, page);
    this.#stop ??= this.#listen();
    // The app gives the focus back to what had it when a dialog or a menu closes.
    frame.focus = (options) => {
      if (this.#lastIn === frame) this.enter(frame, options);
      else HTMLElement.prototype.focus.call(frame, options);
    };
    return () => {
      this.#frames.delete(frame);
      if (this.#takings.some((t) => t.frame === frame)) this.#settle();
      this.#owing.delete(frame);
      if (this.#within === frame) this.#within = null;
      if (this.#lastIn === frame) this.#lastIn = null;
      if (this.#frames.size > 0) return;
      this.#stop?.();
      this.#stop = null;
    };
  }

  /** Puts the focus in a page for the user, who asked for it outside the page. */
  enter(frame: HTMLIFrameElement, options?: FocusOptions): void {
    frame.inert = false;
    this.#pressedOut = 0;
    this.#goIn(frame);
    HTMLElement.prototype.focus.call(frame, options);
    this.look();
  }

  /** The user is in this page, which the window may be about to replace. */
  holds(frame: HTMLIFrameElement | null): boolean {
    return !!frame && this.#within === frame && document.activeElement === frame;
  }

  /** The page's document tells that the user pressed in it, `age` ms ago: a busy page tells late. */
  pressed(frame: HTMLIFrameElement, age = 0): void {
    const now = Date.now();
    if (now - age < this.#pressedElsewhere) return;
    this.#press = { frame, at: now };
    this.#pressedOut = 0;
    if (document.activeElement === frame) this.look();
    else if (this.#sentBack?.frame === frame && now - this.#sentBack.at < ON_THE_WAY_MS) this.enter(frame);
  }

  /** A new document is in the frame. */
  fresh(frame: HTMLIFrameElement): void {
    this.look();
    if (this.#within === frame) this.#frames.get(frame)?.tell(true);
  }

  /** The page's document tells that it has the focus. The window can think it is elsewhere, and the keys go to the page all the same. */
  arrived(frame: HTMLIFrameElement): void {
    if (this.#within === frame && Date.now() - this.#pressedOut < ON_THE_WAY_MS) {
      // They pressed on nothing in particular, and the page took the focus back.
      this.#before = null;
      this.#goOut();
    }
    this.fresh(frame);
    if (this.#within !== frame && document.activeElement !== frame && !this.#usersOwn(frame)) this.#giveBack(frame);
  }

  /** The page's document kept this key from the page, pressed `age` ms ago: a busy page tells late. */
  dropped(frame: HTMLIFrameElement, key: PressedKey, age = 0): void {
    const at = Date.now() - age;
    const data = givenBack(key);
    // Meant for the page, by a user who is in it or on the way there: it is nobody else's.
    const forPage = this.#within === frame || this.#usersOwn(frame);
    const taking = data === null || forPage || at < this.#movedAt || this.#owing.has(frame) || !this.#typesInto() ? null : this.#takingAt(frame, at);
    if (taking) taking.inPage += data;
    else this.#frames.get(frame)?.lost();
  }

  /** The time the page had the focus in which a key was pressed. Null when it did not have it: no key of the user's can come from there. */
  #takingAt(frame: Element, at: number): Taking | null {
    const open = this.#takings.filter((t) => t.frame === frame && !t.over);
    const then = open.find((t) => !t.asked || at <= t.askedAt + ON_ITS_WAY_BACK_MS);
    // The window has not acted yet, and asks when it does.
    if (!then && document.activeElement === frame) return this.#begin(frame);
    return then ?? open.at(-1) ?? null;
  }

  #begin(frame: Element): Taking {
    const taking = { frame, inPage: '', since: '', asked: 0, askedAt: 0, over: false };
    this.#takings.push(taking);
    return taking;
  }

  /** The page's document tells that it has the focus no more, as question `n` asked: it dropped nothing after this. */
  letGo(frame: HTMLIFrameElement, n: number): void {
    if (n >= (this.#owing.get(frame) ?? Infinity)) this.#owing.delete(frame);
    for (const taking of this.#takings) if (taking.frame === frame && taking.asked && taking.asked <= n) taking.over = true;
    this.#giveKeys();
  }

  look(waited = false): void {
    const at = document.activeElement;
    if (!(at instanceof HTMLIFrameElement) || !this.#frames.has(at)) {
      // The user left for nothing in particular: that is where the focus goes back to.
      if (at === document.body) {
        this.#settle();
        if (this.#before) this.#movedAt = Date.now();
        this.#before = null;
      }
      for (const taking of this.#takings) if (!taking.asked) this.#ask(taking);
      this.#giveKeys();
      return this.#goOut();
    }
    if (at === this.#within) return;
    if (this.#usersOwn(at)) return this.#goIn(at);
    // A shut page can still ask for the focus, but takes no press: there is no word to wait for, and the user's keys would be dropped meanwhile.
    // One wait at a time: a page that asks again and again would otherwise make it last.
    if (waited || at.inert || !at.matches(':hover')) return this.#giveBack(at);
    this.#waiting ??= setTimeout(() => {
      this.#waiting = undefined;
      this.look(true);
    }, PRESS_WORD_MS);
  }

  #usersOwn(frame: HTMLIFrameElement): boolean {
    const now = Date.now();
    if (this.#press?.frame === frame && now - this.#press.at < ON_THE_WAY_MS) return true;
    // No key leads into a shut page: it took the focus itself, soon after a Tab that moved nothing.
    if (frame.inert) return false;
    // A Tab that a terminal or a field took for itself moves no focus.
    return !!this.#key && now - this.#key.at < ON_THE_WAY_MS && !this.#key.event.defaultPrevented && ['Tab', 'F6'].includes(this.#key.event.key);
  }

  /** The pointer or the wheel opens a shut page. A Tab from before that led nowhere, and must not count as the way in now. */
  #open(frame: HTMLIFrameElement | undefined): void {
    if (!frame) return;
    frame.inert = false;
    this.#key = null;
  }

  #goIn(frame: HTMLIFrameElement): void {
    if (this.#within !== frame) {
      this.#settle();
      this.#goOut();
    }
    this.#within = this.#lastIn = frame;
    this.#frames.get(frame)?.tell(true);
  }

  #goOut(): void {
    if (!this.#within) return;
    this.#frames.get(this.#within)?.tell(false);
    this.#within = null;
  }

  #giveBack(from: HTMLIFrameElement): void {
    this.#sentBack = { frame: from, at: Date.now() };
    from.inert = true;
    const to = this.#within ?? this.#before;
    this.#put(to, from);
    if (this.#typesInto()) {
      const last = this.#takings.at(-1);
      this.#ask(last?.frame === from && !last.asked ? last : this.#begin(from));
    }
    // Done while the focus was still moving, it can move the window's idea of it only: the keys would go on to the page.
    setTimeout(() => {
      if (from.inert && (document.activeElement === to || document.activeElement === from)) this.#put(to, from);
    });
  }

  /** Where the user is typing, if they are. */
  #typesInto(): HTMLElement | null {
    return !this.#within && isTypingTarget(this.#before) ? this.#before : null;
  }

  #ask(taking: Taking): void {
    taking.asked = ++this.#questions;
    taking.askedAt = Date.now();
    this.#late ??= setTimeout(() => this.#settle(), LET_GO_MS);
    this.#frames.get(taking.frame)?.ask(taking.asked);
  }

  /** A key pressed in the window while one from before it may still be on its way from a page. */
  #hold(event: KeyboardEvent): void {
    const taking = this.#takings.at(-1);
    if (!taking || this.#typing || event.defaultPrevented || MODIFIERS.has(event.key) || document.activeElement !== this.#typesInto()) return;
    const data = givenBack(event);
    // It goes its own way, after what is held.
    if (data === null) return this.#settle();
    event.preventDefault();
    event.stopImmediatePropagation();
    taking.since += data;
  }

  /** Types what the user typed while pages had the focus, as far as it is known to be complete. */
  #giveKeys(): void {
    // Taken again: a field gets text only while it has the focus. The next look gives it back.
    if (!this.#within && this.#frames.has(document.activeElement as Element)) return;
    const upTo = this.#takings.findIndex((t) => !t.over);
    this.#type(this.#takings.splice(0, upTo < 0 ? this.#takings.length : upTo));
  }

  /** Waits for no page any longer. */
  #settle(): void {
    for (const taking of this.#takings) if (taking.asked && !taking.over) this.#owing.set(taking.frame, taking.asked);
    this.#type(this.#takings.splice(0));
  }

  #type(takings: Taking[]): void {
    if (this.#takings.length === 0) {
      clearTimeout(this.#late);
      this.#late = undefined;
    }
    const data = takings.map((t) => t.inPage + t.since).join('');
    if (!data) return;
    this.#typing = true;
    try {
      if (this.#before && this.typist.typeInto(this.#before, data)) return;
    } finally {
      this.#typing = false;
    }
    for (const taking of takings) if (taking.inPage || taking.since) this.#frames.get(taking.frame)?.lost();
  }

  #put(to: HTMLElement | null, from: HTMLIFrameElement): void {
    if (to?.isConnected) {
      if (document.activeElement === to) to.blur();
      HTMLElement.prototype.focus.call(to, { preventScroll: true });
    }
    if (document.activeElement === from) from.blur();
  }

  /** A shut page takes nothing of the pointer's itself: it lands on what holds it. */
  #shutUnder(e: MouseEvent): HTMLIFrameElement | undefined {
    const frame = this.#under(e);
    return frame?.inert ? frame : undefined;
  }

  /** The page under an event that came to the window instead: it is shut, or was until a moment ago. */
  #under(e: MouseEvent): HTMLIFrameElement | undefined {
    return [...this.#frames.keys()].find((frame): frame is HTMLIFrameElement => frame instanceof HTMLIFrameElement && this.#isOver(e, frame));
  }

  #isOver(e: MouseEvent, frame: HTMLIFrameElement): boolean {
    if (!(e.target instanceof Element) || !e.target.contains(frame)) return false;
    const box = frame.getBoundingClientRect();
    if (e.clientX < box.left || e.clientX >= box.right || e.clientY < box.top || e.clientY >= box.bottom) return false;
    // A part of it can be scrolled out of sight, or lie under something. Only an open one is found.
    const shut = frame.inert;
    frame.inert = false;
    const seen = document.elementFromPoint(e.clientX, e.clientY) === frame;
    frame.inert = shut;
    return seen;
  }

  /** Where an event is, at the page's own coordinates. */
  #inside(e: MouseEvent, frame: HTMLIFrameElement): { x: number; y: number } {
    const box = frame.getBoundingClientRect();
    const scale = frame.offsetWidth / box.width || 1;
    return { x: (e.clientX - box.left) * scale - frame.clientLeft, y: (e.clientY - box.top) * scale - frame.clientTop };
  }

  #listen(): () => void {
    const ends = new AbortController();
    const on = { capture: true, signal: ends.signal };
    this.#before = document.activeElement instanceof HTMLElement && !this.#frames.has(document.activeElement) ? document.activeElement : null;
    window.addEventListener('keydown', (event) => {
      this.#typedAt = Date.now();
      this.#key = { event, at: this.#typedAt };
      this.#hold(event);
    }, on);
    window.addEventListener('pointermove', (e) => {
      // A page that opened under a press would get its end without its beginning.
      if (e.pointerType === 'touch' || e.buttons !== 0 || Date.now() - this.#typedAt < TYPING_MS) return;
      this.#open(this.#shutUnder(e));
    }, { ...on, passive: true });
    window.addEventListener('pointerdown', (e) => {
      // Before the press moves the focus.
      this.#settle();
      this.#key = this.#press = null;
      this.#pressedElsewhere = Date.now() - Math.max(0, performance.now() - e.timeStamp);
      const frame = this.#under(e);
      this.#pressOn = frame && { frame, ...this.#inside(e, frame) };
      // A swipe sends no wheel. What the finger does next is the page's.
      if (frame && e.pointerType === 'touch') frame.inert = false;
    }, on);
    // A button that keeps the focus where it is prevents this one.
    window.addEventListener('mousedown', (e) => {
      if (e.defaultPrevented) return;
      this.#pressedOut = Date.now();
      // The focus goes after this event, to nothing when nothing was hit. A frame inside a page tells nobody when it takes it back.
      setTimeout(() => this.look());
    }, { signal: ends.signal });
    window.addEventListener('click', (e) => {
      const from = this.#pressOn;
      this.#pressOn = undefined;
      if (!e.isTrusted || !from?.frame.isConnected || !this.#isOver(e, from.frame)) return;
      const frame = from.frame;
      // Before the focus moves: that can scroll what is around the page.
      const { shiftKey, ctrlKey, altKey, metaKey } = e;
      const press = { fromX: from.x, fromY: from.y, ...this.#inside(e, frame), shiftKey, ctrlKey, altKey, metaKey };
      // It was meant for the page: the pane around it would take the focus to its command line.
      e.stopPropagation();
      this.enter(frame);
      this.#frames.get(frame)?.hand(press);
    }, on);
    window.addEventListener('wheel', (e) => this.#open(this.#shutUnder(e)), { ...on, passive: true });
    document.addEventListener('focusin', (e) => {
      if (this.#frames.has(e.target as Element)) return this.look();
      // Whatever the user did before has had its effect.
      this.#key = this.#press = null;
      this.#pressedOut = 0;
      if (e.target !== this.#before) {
        this.#settle();
        this.#movedAt = Date.now();
      }
      this.#before = e.target as HTMLElement;
      this.#goOut();
    }, on);
    window.addEventListener('blur', (e) => { if (e.target === window) this.look(); }, on);
    const looking = setInterval(() => this.look(), LOOK_EVERY_MS);
    return () => {
      ends.abort();
      clearInterval(looking);
      clearTimeout(this.#waiting);
      this.#waiting = undefined;
      this.#settle();
      this.#within = this.#lastIn = this.#before = this.#key = this.#press = this.#sentBack = null;
      this.#pressOn = undefined;
    };
  }
}

/** The window has one focus. */
export const frameFocus = new FrameFocus();
