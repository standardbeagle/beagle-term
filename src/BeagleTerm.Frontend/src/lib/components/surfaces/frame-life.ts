/**
 * The life of a page in a frame (`SurfaceFrame.svelte`). Each load the window starts has a frame element of its own and is spoken with
 * over a MessagePort of the first document in it (public/frame.html), which belongs to that document and ends with it.
 */

/** How long the empty page may take to say hello before the user is told: a phone fetches it over its own connection. */
export const OPENS_WITHIN_MS = 20_000;
/** How long a page may take to say it is still there, when something loaded in its frame that may not be it (`doubtful`). */
export const STILL_THERE_MS = 5_000;
/** A window that was busy itself reads what came meanwhile before it counts the page as gone. */
export const LAST_WORD_MS = 250;
/** A page that left is put back; one that leaves again within this time is not, or it would go round for good. */
export const PUT_BACK_EVERY_MS = 10_000;

/** `opening`: the window started a load. `live`: its document has the port. `left`: the frame is taken down and says so. */
export type FrameState = 'opening' | 'live' | 'left';

type Port = Pick<MessagePort, 'postMessage' | 'close'>;

export class FrameLife<P extends Port = MessagePort> {
  state: FrameState = 'opening';
  /** The load the window started last. */
  load = 1;
  #port: P | null = null;
  #putBackAt = -Infinity;
  /** Put back, and not heard of yet: its time starts when it is there again, however long it takes to open. */
  #returning = false;
  /** How often something loaded in the frame since `open`, and how often the page said that it did: a page can write itself anew. */
  #loads = 0;
  #said = 0;

  constructor(private readonly now: () => number = Date.now) {}

  /** The window starts a load: whatever was in the frame is no longer spoken with. */
  open(): number {
    this.#drop();
    this.state = 'opening';
    this.#loads = 0;
    this.#said = 0;
    return ++this.load;
  }

  /** Another page, or the user asked for this one again: what the last one did does not count against it. */
  openFresh(): number {
    this.#putBackAt = -Infinity;
    this.#returning = false;
    return this.open();
  }

  /** The first document of the frame made for `load` gave its port. Only the load the window started last is taken, and only once. */
  hello(load: number, port: P): boolean {
    if (this.state !== 'opening' || load !== this.load) {
      port.close();
      return false;
    }
    if (this.#returning) this.#putBackAt = this.now();
    this.#returning = false;
    this.#port = port;
    this.state = 'live';
    return true;
  }

  /** To the page, or to nobody. */
  tell(message: Record<string, unknown>): void {
    this.#port?.postMessage({ beagle: 1, ...message });
  }

  /** Something loaded in the frame. */
  loaded(): void {
    this.#loads += 1;
  }

  /** The page's own word that it has loaded, said once for each load, before any script of its program hears of it. */
  saidLoaded(): void {
    this.#said += 1;
  }

  /** Whether what loaded may be another document: after the empty page's, a load the page did not speak of. A page that is only busy is not in doubt. */
  get doubtful(): boolean {
    return this.state === 'live' && this.#loads > this.#said + 1;
  }

  /** Whether `port` is the one spoken over now: what an earlier one still had on its way is not the page's any more. */
  speaks(port: P): boolean {
    return this.#port === port;
  }

  /**
   * The page is no longer in its frame. `moved`: the window took the frame elsewhere in its own document, which loads it anew, so it
   * does not count. Says whether to open the page again; else the frame is to be taken down.
   */
  gone(moved = false): 'again' | 'stop' {
    this.#drop();
    if (moved) return 'again';
    const now = this.now();
    if (now - this.#putBackAt < PUT_BACK_EVERY_MS) {
      this.state = 'left';
      return 'stop';
    }
    this.#putBackAt = now;
    this.#returning = true;
    return 'again';
  }

  end(): void {
    this.#drop();
  }

  #drop(): void {
    this.#port?.close();
    this.#port = null;
  }
}
