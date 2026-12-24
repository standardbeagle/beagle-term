/**
 * Who has the keyboard when a page of a program's is on screen (`SurfaceFrame.svelte`; model
 * `tests/Statewalk/models/checked/frame-focus.kdl`).
 *
 * A page can take the focus by itself, and the browser lets it: what the user types for their terminal would go to the page. Here the
 * focus is in a page only after the user went there, by a press in it, by Tab or F6, or by the button before the frame. From
 * anywhere else it goes back to where it was, and until it has, the page's document lets no key through (the bridge in SurfaceFrame).
 */

/** How long after the key or the press the focus may arrive in the page: it is another process, and may be slow. */
export const ON_THE_WAY_MS = 500;
/** The page's word of a press can come after the focus it moved. Waited for only while the pointer is over the page. */
export const PRESS_WORD_MS = 100;
/** The browser tells nobody when the focus goes from one frame to another, or moves while the window is in the background. */
export const LOOK_EVERY_MS = 250;

type Tell = (allowed: boolean) => void;

export class FrameFocus {
  #frames = new Map<Element, Tell>();
  /** The frame the user is in. */
  #within: HTMLIFrameElement | null = null;
  /** What had the focus last, outside every frame. */
  #before: HTMLElement | null = null;
  #key: { event: KeyboardEvent; at: number } | null = null;
  #press: { frame: Element; at: number } | null = null;
  #sentBack: { frame: Element; at: number } | null = null;
  #waiting: ReturnType<typeof setTimeout> | undefined;
  #stop: (() => void) | null = null;

  /** `tell` lets the page's document take keys, or not. */
  guard(frame: HTMLIFrameElement, tell: Tell): () => void {
    this.#frames.set(frame, tell);
    this.#stop ??= this.#listen();
    return () => {
      this.#frames.delete(frame);
      if (this.#within === frame) this.#within = null;
      if (this.#frames.size > 0) return;
      this.#stop?.();
      this.#stop = null;
    };
  }

  /** Puts the focus in a page for the user, who asked for it outside the page. */
  enter(frame: HTMLIFrameElement): void {
    this.#goIn(frame);
    frame.focus();
    this.look();
  }

  /** The page's document tells that the user pressed in it. */
  pressed(frame: HTMLIFrameElement): void {
    const now = Date.now();
    this.#press = { frame, at: now };
    if (document.activeElement === frame) this.look();
    else if (this.#sentBack?.frame === frame && now - this.#sentBack.at < ON_THE_WAY_MS) this.enter(frame);
  }

  /** The page's document tells that it has the focus, or is a new one in its frame. */
  arrived(frame: HTMLIFrameElement): void {
    this.look();
    if (this.#within === frame) this.#frames.get(frame)?.(true);
  }

  look(waited = false): void {
    const at = document.activeElement;
    if (!(at instanceof HTMLIFrameElement) || !this.#frames.has(at)) return this.#goOut();
    if (at === this.#within) return;
    if (this.#usersOwn(at)) return this.#goIn(at);
    // One wait at a time: a page that asks again and again would otherwise make it last.
    if (waited || !at.matches(':hover')) return this.#giveBack(at);
    this.#waiting ??= setTimeout(() => {
      this.#waiting = undefined;
      this.look(true);
    }, PRESS_WORD_MS);
  }

  #usersOwn(frame: Element): boolean {
    const now = Date.now();
    if (this.#press?.frame === frame && now - this.#press.at < ON_THE_WAY_MS) return true;
    // A Tab that a terminal or a field took for itself moves no focus.
    return !!this.#key && now - this.#key.at < ON_THE_WAY_MS && !this.#key.event.defaultPrevented && ['Tab', 'F6'].includes(this.#key.event.key);
  }

  #goIn(frame: HTMLIFrameElement): void {
    if (this.#within !== frame) this.#goOut();
    this.#within = frame;
    this.#frames.get(frame)?.(true);
  }

  #goOut(): void {
    if (!this.#within) return;
    this.#frames.get(this.#within)?.(false);
    this.#within = null;
  }

  #giveBack(from: HTMLIFrameElement): void {
    this.#sentBack = { frame: from, at: Date.now() };
    const to = this.#within ?? this.#before;
    if (to?.isConnected) to.focus({ preventScroll: true });
    if (document.activeElement === from) from.blur();
  }

  #listen(): () => void {
    const ends = new AbortController();
    const on = { capture: true, signal: ends.signal };
    this.#before = document.activeElement instanceof HTMLElement && !this.#frames.has(document.activeElement) ? document.activeElement : null;
    window.addEventListener('keydown', (event) => (this.#key = { event, at: Date.now() }), on);
    window.addEventListener('pointerdown', () => (this.#key = null), on);
    document.addEventListener('focusin', (e) => {
      if (this.#frames.has(e.target as Element)) return this.look();
      // Whatever the user did before has had its effect.
      this.#key = this.#press = null;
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
      this.#within = this.#before = this.#key = this.#press = this.#sentBack = null;
    };
  }
}

/** The window has one focus. */
export const frameFocus = new FrameFocus();
