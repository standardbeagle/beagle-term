// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { SessionState } from '$lib/web/device-auth';
import { createPhonePage, LINK_FOR_MS, phoneOffer } from './phone-page.svelte';

type Reply = { status?: number; body?: unknown } | Error;
const LINK = 'https://box.example:8444/.beagleterm/open/t1';
const opened = { body: { id: 'pg_1', link: LINK, computer: 'box', port: 5173 } };
const from = { url: 'http://localhost:5173/docs?a=b#part', processId: 'p1', sessionManagerId: 'host:me@box:22' };
const settle = () => vi.advanceTimersByTimeAsync(0);

/** A web host that answers each request with the next reply of its kind (the last one repeats). */
function host(replies: { look?: Reply[]; open?: Reply[]; close?: Reply[] }) {
  const calls: Array<{ path: string; body: unknown }> = [];
  const tabs: string[] = [];
  const signIn = vi.fn(async (): Promise<SessionState> => 'ok');
  const pages = createPhonePage({
    fetch: async (path, init) => {
      const kind = path.endsWith('/open') ? 'open' : path.endsWith('/close') ? 'close' : 'look';
      expect(init.method ?? 'GET').toBe(kind === 'look' ? 'GET' : 'POST');
      if (kind !== 'look') calls.push({ path, body: JSON.parse(String(init.body)) });
      const left = replies[kind] ?? [{ body: { available: true, page: null } }];
      const r = left.length > 1 ? left.shift()! : left[0];
      if (r instanceof Error) throw r;
      const status = r.status ?? 200;
      return new Response(status === 204 ? null : JSON.stringify(r.body ?? {}), { status });
    },
    signIn,
    openTab: (link) => tabs.push(link)
  });
  return { pages, calls, tabs, signIn };
}

beforeEach(() => { vi.useFakeTimers(); });
afterEach(() => { vi.useRealTimers(); });

describe('a localhost page on the phone', () => {
  it('opens in a new tab, keeps its #part, and is named until it is closed', async () => {
    const h = host({ open: [opened], close: [{ status: 204 }] });
    expect(await h.pages.open(from)).toBeNull();
    expect(h.calls).toEqual([{ path: '/api/pages/open', body: { sessionManagerId: 'host:me@box:22', port: 5173, path: '/docs?a=b' } }]);
    expect(h.tabs).toEqual([LINK + '#part']);
    expect(h.pages.page).toEqual({ id: 'pg_1', computer: 'box', port: 5173 });
    expect(h.pages.link).toBe(LINK + '#part');
    await vi.advanceTimersByTimeAsync(LINK_FOR_MS);
    expect(h.pages.link).toBeNull();
    expect(h.pages.page).not.toBeNull();
    await h.pages.close();
    expect(h.calls.at(-1)).toEqual({ path: '/api/pages/close', body: { id: 'pg_1' } });
    expect(h.pages.page).toBeNull();
  });

  it('names the page that closed for this one, for as long as this one is open', async () => {
    const h = host({ open: [{ body: { ...opened.body, closed: { computer: 'box', port: 3000 } } }], close: [{ status: 204 }] });
    await h.pages.open(from);
    expect(h.pages.earlier).toEqual({ computer: 'box', port: 3000 });
    await h.pages.close();
    expect(h.pages.earlier).toBeNull();
  });

  it('takes port 80 when the link names none', async () => {
    const h = host({ open: [opened] });
    await h.pages.open({ ...from, url: 'http://localhost/' });
    expect(h.calls[0].body).toMatchObject({ port: 80, path: '/' });
  });

  it('says why it did not open, and opens no tab', async () => {
    const h = host({ open: [{ status: 409, body: { error: 'port' } }, { status: 500 }, new Error('offline')] });
    expect(await h.pages.open(from)).toContain('port cannot be opened');
    expect(await h.pages.open(from)).toContain('did not open');
    expect(await h.pages.open(from)).toContain('did not answer');
    expect(h.tabs).toEqual([]);
    expect(h.pages.page).toBeNull();
  });

  it('signs in again when the session ended, once', async () => {
    const h = host({ open: [{ status: 401 }, opened] });
    expect(await h.pages.open(from)).toBeNull();
    expect(h.signIn).toHaveBeenCalledOnce();
    const out = host({ open: [{ status: 401, body: { error: 'no-session' } }] });
    expect(await out.pages.open(from)).not.toBeNull();
    expect(out.calls).toHaveLength(2);
  });

  it('stays named, with the reason, when Close got no answer', async () => {
    const h = host({ open: [opened], close: [new Error('offline'), { status: 204 }] });
    await h.pages.open(from);
    await h.pages.close();
    expect(h.pages.page?.id).toBe('pg_1');
    expect(h.pages.problem).toContain('Not closed');
    await h.pages.close();
    expect(h.pages.page).toBeNull();
    expect(h.pages.problem).toBeNull();
  });

  it('notices that the host closed it, and stops asking when no longer watched', async () => {
    const look = (page: unknown) => ({ body: { available: true, page } });
    const h = host({ look: [look({ id: 'pg_0', computer: 'box', port: 3000 }), look(null)] });
    const stop = h.pages.watch();
    await settle();
    expect(h.pages.available).toBe(true);
    expect(h.pages.page?.port).toBe(3000);
    await vi.advanceTimersByTimeAsync(60_000);
    expect(h.pages.page).toBeNull();
    stop();
    expect(h.pages.available).toBe(false);
    await h.pages.refresh();
    expect(h.pages.available).toBe(false);
  });

  it('an answer from before the page opened does not take it away', async () => {
    let answer!: (r: Response) => void;
    const pages = createPhonePage({
      fetch: (path) => path.endsWith('/open')
        ? Promise.resolve(new Response(JSON.stringify(opened.body)))
        : new Promise((done) => (answer = done)),
      signIn: async () => 'ok',
      openTab: () => {}
    });
    const stop = pages.watch();
    await pages.open(from);
    answer(new Response(JSON.stringify({ available: true, page: null })));
    await settle();
    expect(pages.page?.id).toBe('pg_1');
    stop();
  });

  it('is offered where the host opens pages, for a link whose terminal is known', () => {
    const open = vi.fn(async () => null);
    expect(phoneOffer({ available: false, open }, from)).toEqual({});
    expect(phoneOffer({ available: true, open }, { ...from, processId: null })).toEqual({});
    void phoneOffer({ available: true, open }, { processId: 'p1', sessionManagerId: null }).onphone!('http://localhost:1/');
    expect(open).toHaveBeenCalledWith({ url: 'http://localhost:1/', processId: 'p1', sessionManagerId: null });
  });
});
