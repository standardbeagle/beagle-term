/**
 * The window's end of the browser-panel bridge (see `src/BeagleTerm/App/Browser/bridge.js`).
 *
 * Commands go to the page as `{ __bt: 1, id, cmd, args }` and are answered with `{ __bt: 1, id, ok,
 * result | error }`. A reply settles the call whose id it carries and no other; unsolicited events
 * (`ready`, `url`, `navigate`) carry no id and go to the event handler.
 *
 * A command goes with its document: one the old page had, or that arrived between two pages, is never
 * answered. Each page says which commands it has (`got`). When a new page starts, `hello` is sent after
 * everything sent so far; once the page has `hello`, a command it does not have will not come, and that
 * call fails at once. It is not sent again: the old page may have done it. Only `wait_for`, which does
 * nothing but look, is asked again of the new page, for the time it has left. A page without the bridge
 * script (a PDF, the proxy's error page) never starts, so there a lost command still waits its time.
 * Model: `panel-page-replaced`. Nothing here touches the DOM —
 * the panel supplies `post` (the iframe's `contentWindow.postMessage`) and feeds `handleMessage`
 * only messages whose `source` is its own iframe.
 */

export interface BridgeEvent {
  event: 'ready' | 'url' | 'navigate' | 'telemetry' | string;
  url?: string;
  title?: string;
  /** `telemetry` only: what the page collected since its last batch (see bridge.js). */
  events?: unknown[];
  /** `telemetry` only: events the page could not hold since its last batch. */
  dropped?: number;
}

export interface BridgeClient {
  call(cmd: string, args: Record<string, unknown> | undefined, timeoutMs?: number): Promise<unknown>;
  /** Returns true when the message belonged to the bridge protocol. */
  handleMessage(data: unknown): boolean;
  /** Fails every call still waiting (the page navigated away or the panel closed). */
  dispose(reason: string): void;
}

export const PAGE_REPLACED = 'The page was replaced before it answered. Look at the page before you repeat the command.';

export const DEFAULT_BRIDGE_TIMEOUT_MS = 15_000;

/** What the page takes for a `wait_for` without a time (bridge.js). */
const DEFAULT_WAIT_MS = 10_000;

interface Waiting {
  cmd: string;
  args: Record<string, unknown>;
  sentAt: number;
  resolve: (v: unknown) => void;
  reject: (e: Error) => void;
  timer: ReturnType<typeof setTimeout>;
  /** The page that has it. */
  doc?: string;
}

export function createBridgeClient(
  post: (message: Record<string, unknown>) => void,
  onEvent: (event: BridgeEvent) => void
): BridgeClient {
  let nextId = 1;
  const pending = new Map<number, Waiting>();
  /** The newest page and the `hello` sent to it, until it says it has it. */
  let started: { doc: string; hello: number } | null = null;

  /** Posts a command under a new id. */
  function send(entry: Waiting, args: Record<string, unknown>): void {
    const id = nextId++;
    entry.doc = undefined;
    pending.set(id, entry);
    try {
      post({ __bt: 1, id, cmd: entry.cmd, args });
    } catch (e) {
      clearTimeout(entry.timer);
      pending.delete(id);
      entry.reject(e instanceof Error ? e : new Error(String(e)));
    }
  }

  /** The page `doc` has the command `id`. */
  function received(id: number, doc: string): void {
    const entry = pending.get(id);
    if (entry) entry.doc = doc;
    if (started?.hello !== id || started.doc !== doc) return;
    started = null;
    for (const [sent, waiting] of [...pending]) {
      if (sent > id || waiting.doc === doc) continue;
      pending.delete(sent);
      if (waiting.cmd === 'wait_for') {
        const whole = typeof waiting.args.timeoutMs === 'number' ? waiting.args.timeoutMs : DEFAULT_WAIT_MS;
        send(waiting, { ...waiting.args, timeoutMs: Math.max(1, whole - (Date.now() - waiting.sentAt)) });
        continue;
      }
      clearTimeout(waiting.timer);
      waiting.reject(new Error(PAGE_REPLACED));
    }
  }

  function pageStarted(doc: string): void {
    started = { doc, hello: nextId++ };
    try {
      post({ __bt: 1, id: started.hello, cmd: 'hello', args: {} });
    } catch {
      started = null; // no page to ask: the calls end by their own time
    }
  }

  return {
    call(cmd, args, timeoutMs = DEFAULT_BRIDGE_TIMEOUT_MS) {
      return new Promise<unknown>((resolve, reject) => {
        const entry: Waiting = {
          cmd,
          args: args ?? {},
          sentAt: Date.now(),
          resolve,
          reject,
          timer: setTimeout(() => {
            for (const [id, waiting] of pending) if (waiting === entry) pending.delete(id);
            reject(new Error(`The page did not answer "${cmd}" within ${Math.round(timeoutMs / 1000)}s`));
          }, timeoutMs)
        };
        send(entry, entry.args);
      });
    },

    handleMessage(data) {
      if (!data || typeof data !== 'object') return false;
      const m = data as Record<string, unknown>;
      if (m.__bt !== 1) return false;
      if (typeof m.got === 'number' && typeof m.doc === 'string') {
        received(m.got, m.doc);
        return true;
      }
      if (m.event === 'start' && typeof m.doc === 'string') {
        pageStarted(m.doc);
        return true;
      }
      if (typeof m.id === 'number') {
        const entry = pending.get(m.id);
        if (!entry) return true; // late reply to a call that already timed out
        pending.delete(m.id);
        clearTimeout(entry.timer);
        if (m.ok === true) entry.resolve(m.result);
        else entry.reject(new Error(typeof m.error === 'string' && m.error ? m.error : 'The page reported an error'));
        return true;
      }
      if (typeof m.event === 'string') {
        onEvent({
          event: m.event,
          url: typeof m.url === 'string' ? m.url : undefined,
          title: typeof m.title === 'string' ? m.title : undefined,
          ...(m.event === 'telemetry'
            ? {
                events: Array.isArray(m.events) ? m.events : [],
                dropped: typeof m.dropped === 'number' && m.dropped > 0 ? m.dropped : 0
              }
            : {})
        });
      }
      return true;
    },

    dispose(reason) {
      for (const [id, entry] of pending) {
        clearTimeout(entry.timer);
        entry.reject(new Error(reason));
        pending.delete(id);
      }
    }
  };
}

/**
 * Maps an address the page reports (its URL on the loopback proxy) back to the real address the
 * user asked for. Leaves anything that is not on the proxy untouched.
 */
export function toTargetUrl(shown: string, proxyBase: string, targetOrigin: string): string {
  if (shown === proxyBase || shown.startsWith(proxyBase + '/') || shown.startsWith(proxyBase + '?')) {
    return targetOrigin + shown.slice(proxyBase.length);
  }
  return shown;
}

/**
 * What a person typed in an address field, as an address: anything with a scheme is left alone, a bare
 * `localhost:5173` or `example.com/docs` gets `http://`. Empty input is null.
 */
export function normalizeBrowserAddress(input: string): string | null {
  const text = input.trim();
  if (!text) return null;
  return /^[a-z][a-z0-9+.-]*:\/\//i.test(text) ? text : `http://${text}`;
}
