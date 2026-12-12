import { describe, it, expect, vi } from 'vitest';
import {
  DEFAULT_TEXT,
  FOCUS_MESSAGE,
  installServiceWorker,
  notificationFor,
  SKIP_WAITING_MESSAGE,
  openFromNotification,
  parsePayload,
  refFromHash,
  urlForRef,
  type ClientsLike,
  type NotificationClickEventLike,
  type PushEventLike,
  type WindowClientLike,
  type WorkerScopeLike
} from './push-notify';
import * as page from './push-client';

/** A service worker scope with nothing behind it: records what the worker shows and opens. */
function fakeScope(windows: WindowClientLike[] = []) {
  const listeners: Record<string, (e: never) => void> = {};
  const shown: Array<{ title: string; options: ReturnType<typeof notificationFor>['options'] }> = [];
  const opened: string[] = [];
  const badges: number[] = [];
  const clients: ClientsLike = {
    matchAll: vi.fn(async () => windows),
    openWindow: vi.fn(async (url: string) => {
      opened.push(url);
      return null;
    }),
    claim: vi.fn(async () => {})
  };
  const scope = {
    clients,
    registration: {
      showNotification: vi.fn(async (title: string, options: ReturnType<typeof notificationFor>['options']) => {
        shown.push({ title, options });
      })
    },
    navigator: { setAppBadge: vi.fn(async (n?: number) => void badges.push(n ?? -1)) },
    skipWaiting: vi.fn(async () => {}),
    addEventListener: (type: string, l: (e: never) => void) => {
      listeners[type] = l;
    }
  } as unknown as WorkerScopeLike;
  installServiceWorker(scope);
  const waits: Promise<unknown>[] = [];
  const event = <T>(extra: T) => ({ ...extra, waitUntil: (p: Promise<unknown>) => void waits.push(p) });
  return {
    shown,
    opened,
    badges,
    clients,
    skipWaiting: (scope as unknown as { skipWaiting: ReturnType<typeof vi.fn> }).skipWaiting,
    message(data: unknown) {
      (listeners.message as (e: { data: unknown }) => void)({ data });
    },
    async push(data: unknown, raw?: PushEventLike['data']) {
      const e = event<Omit<PushEventLike, 'waitUntil'>>({ data: raw === undefined ? { json: () => data } : raw });
      (listeners.push as (e: PushEventLike) => void)(e);
      await Promise.all(waits);
    },
    async click(data: unknown) {
      const close = vi.fn();
      const e = event<Omit<NotificationClickEventLike, 'waitUntil'>>({ notification: { data, close } });
      (listeners.notificationclick as (e: NotificationClickEventLike) => void)(e);
      await Promise.all(waits);
      return close;
    }
  };
}

describe('the service worker: what a push shows', () => {
  it('says only "An agent needs you" when the device did not opt in to names, and tags the item', async () => {
    const sw = fakeScope();
    await sw.push({ kind: 'needs-input', ref: 'term:p1', count: 2 });
    expect(sw.shown).toHaveLength(1);
    expect(sw.shown[0].title).toBe('BeagleTerm');
    expect(sw.shown[0].options.body).toBe(DEFAULT_TEXT);
    expect(sw.shown[0].options.tag).toBe('term:p1'); // one notification per item: a newer push replaces it
    expect(sw.shown[0].options.renotify).toBe(true);
    expect(sw.shown[0].options.data).toEqual({ url: '/m/#ref=term%3Ap1', ref: 'term:p1' });
    expect(sw.badges).toEqual([2]);
  });

  it('names the terminal only when the push carries its name (the opt-in is the host’s)', () => {
    const named = notificationFor(parsePayload({ kind: 'needs-input', ref: 'term:p1', count: 1, name: 'Refactor the parser' }));
    expect(named.options.body).toBe('Refactor the parser needs you');
    expect(notificationFor(parsePayload({ kind: 'turn-ended', ref: 'term:p1', count: 0, name: 'Build' })).options.body).toBe('Build finished');
    expect(notificationFor(parsePayload({ kind: 'turn-ended', ref: 'term:p1', count: 0 })).options.body).toBe('An agent finished');
    expect(notificationFor(parsePayload({ kind: 'consent', ref: 'term:p1', count: 1 })).options.body).toBe(DEFAULT_TEXT);
    expect(notificationFor(parsePayload({ kind: 'ask', ref: 'post:q1', count: 1 })).options.body).toBe(DEFAULT_TEXT);
  });

  it('says how many for a catch-up, and stays content-free for anything it does not know', () => {
    expect(notificationFor(parsePayload({ kind: 'catch-up', ref: 'term:p1', count: 4 })).options.body).toBe('4 agents need you');
    expect(notificationFor(parsePayload({ kind: 'something-new', ref: null, count: 1 })).options.body).toBe(DEFAULT_TEXT);
    expect(notificationFor(parsePayload(null)).options.body).toBe(DEFAULT_TEXT);
  });

  it('shows something even for a push it cannot read (a silent push costs the subscription on iOS)', async () => {
    const sw = fakeScope();
    await sw.push(undefined, {
      json: () => {
        throw new Error('not json');
      }
    });
    await sw.push(undefined, null);
    expect(sw.shown.map((n) => n.options.body)).toEqual([DEFAULT_TEXT, DEFAULT_TEXT]);
  });

  it('bounds and cleans a name', () => {
    const p = parsePayload({ kind: 'needs-input', ref: 'term:p', count: 1, name: 'a\u0007b' + 'x'.repeat(200) });
    expect(p.name).not.toContain('\u0007');
    expect(p.name!.length).toBeLessThanOrEqual(80);
    expect(parsePayload({ count: -3 }).count).toBe(0);
  });
});

describe('the service worker: where a tap goes', () => {
  it('opens /m/#ref=… when no inbox is open', async () => {
    const sw = fakeScope([]);
    const close = await sw.click({ url: '/m/#ref=term%3Ap1', ref: 'term:p1' });
    expect(close).toHaveBeenCalled();
    expect(sw.opened).toEqual(['/m/#ref=term%3Ap1']);
  });

  it('focuses an open inbox and tells it which item, rather than opening another', async () => {
    const inbox: WindowClientLike = { url: 'https://box.ts.net:8443/m/', focus: vi.fn(async () => null), postMessage: vi.fn() };
    const other: WindowClientLike = { url: 'https://box.ts.net:8443/pair', focus: vi.fn(async () => null), postMessage: vi.fn() };
    await openFromNotification(fakeScope().clients, { ref: 'post:q1' });
    const sw = fakeScope([other, inbox]);
    await sw.click({ url: '/m/#ref=post%3Aq1', ref: 'post:q1' });
    expect(inbox.postMessage).toHaveBeenCalledWith({ type: FOCUS_MESSAGE, ref: 'post:q1' });
    expect(inbox.focus).toHaveBeenCalled();
    expect(other.postMessage).not.toHaveBeenCalled();
    expect(sw.opened).toEqual([]);
  });

  it('a test push or catch-up with no item opens the inbox itself', async () => {
    const sw = fakeScope([]);
    await sw.click({ ref: null });
    expect(sw.opened).toEqual(['/m/']);
  });
});

describe('the page and the worker agree', () => {
  it('on the message a tap sends and on the #ref URL', () => {
    expect(page.FOCUS_MESSAGE).toBe(FOCUS_MESSAGE);
    for (const ref of ['term:p1', 'post:abc-123', 'term:0f3e/9']) {
      expect(page.refFromHash(new URL(urlForRef(ref), 'https://x').hash)).toBe(ref);
      expect(refFromHash(new URL(urlForRef(ref), 'https://x').hash)).toBe(ref);
    }
    for (const hash of ['', '#', '#ref=', '#ref=javascript%3Aalert(1)', '#ref=%E0%A4%A', '#other=term%3Ap1']) {
      expect(page.refFromHash(hash)).toBeNull();
      expect(refFromHash(hash)).toBeNull();
    }
  });
});

describe('the service worker: a newer build', () => {
  it('takes over when the page’s Refresh asks it to, and ignores any other message', () => {
    const w = fakeScope();
    const before = w.skipWaiting.mock.calls.length;
    w.message({ type: 'something-else' });
    w.message(null);
    expect(w.skipWaiting.mock.calls.length).toBe(before);
    w.message({ type: SKIP_WAITING_MESSAGE });
    expect(w.skipWaiting.mock.calls.length).toBe(before + 1);
  });
});

describe('the service worker never serves a stale shell', () => {
  it('intercepts no fetch, takes over at once, and clears any cache an older build left', async () => {
    const listeners: Record<string, (e: never) => void> = {};
    const deleted: string[] = [];
    const claim = vi.fn(async () => {});
    const skipWaiting = vi.fn(async () => {});
    const scope = {
      clients: { matchAll: vi.fn(), openWindow: vi.fn(), claim },
      registration: { showNotification: vi.fn() },
      caches: { keys: async () => ['old-shell', 'old-assets'], delete: async (n: string) => (deleted.push(n), true) },
      skipWaiting,
      addEventListener: (type: string, l: (e: never) => void) => {
        listeners[type] = l;
      }
    } as unknown as WorkerScopeLike;
    installServiceWorker(scope);

    // No fetch listener: navigations and bundles go to the network, which sends them no-store.
    expect(listeners.fetch).toBeUndefined();
    (listeners.install as (e: unknown) => void)({ waitUntil: () => {} });
    expect(skipWaiting).toHaveBeenCalled();
    const waits: Promise<unknown>[] = [];
    (listeners.activate as (e: unknown) => void)({ waitUntil: (p: Promise<unknown>) => void waits.push(p) });
    await Promise.all(waits);
    expect(claim).toHaveBeenCalled();
    expect(deleted).toEqual(['old-shell', 'old-assets']);
  });
});
