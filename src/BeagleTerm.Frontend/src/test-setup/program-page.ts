/**
 * The empty page in a `SurfaceFrame`'s frame (public/frame.html), played by the test: happy-dom loads no page in a frame. It says hello
 * once, as the real one does after its load, and keeps what the window tells it.
 */
class ProgramPage {
  readonly told: Record<string, unknown>[] = [];
  /** The window's end: it hears `say`, and `tell` arrives in `told`. */
  readonly port = {
    onmessage: null as ((e: { data: unknown }) => void) | null,
    postMessage: (m: Record<string, unknown>) => void this.told.push(m),
    close: () => {},
    addEventListener: () => {}
  };

  constructor(frame: HTMLIFrameElement) {
    const own = {};
    Object.defineProperty(frame, 'contentWindow', { value: own });
    helloFrom(own, this.port);
  }

  /** What the program's page says to the window. */
  say(message: Record<string, unknown>): void {
    this.port.onmessage?.({ data: { beagle: 1, ...message } });
  }

  /** The document the window wants drawn. */
  get html(): string {
    return String(this.told.findLast((m) => m.type === 'page')?.html ?? '');
  }
}

/** Someone says hello to the window: `source` is the window it comes from. */
export function helloFrom(source: unknown, port: unknown): void {
  const hello = new MessageEvent('message', { data: { beagle: 1, type: 'hello' } });
  Object.defineProperty(hello, 'source', { value: source });
  Object.defineProperty(hello, 'ports', { value: [port] });
  window.dispatchEvent(hello);
}

const pages = new WeakMap<HTMLIFrameElement, ProgramPage>();

export function pageIn(frame: HTMLIFrameElement): ProgramPage {
  let page = pages.get(frame);
  if (!page) pages.set(frame, (page = new ProgramPage(frame)));
  return page;
}

/** What the frame shows; empty while there is none. */
export function shownIn(frame: Element | null | undefined): string {
  return frame ? pageIn(frame as HTMLIFrameElement).html : '';
}
