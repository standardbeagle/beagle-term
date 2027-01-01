// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { SessionState } from '$lib/web/device-auth';
import { createPhonePage, LINK_FOR_MS, LOAD_MS, phoneOffer } from './phone-page.svelte';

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
      const left = replies[kind] ?? [{ body: { available: true, pages: [] } }];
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
    expect(await h.pages.openLink(from)).toBeNull();
    expect(h.calls).toEqual([{ path: '/api/pages/open', body: { sessionManagerId: 'host:me@box:22', port: 5173, path: '/docs?a=b' } }]);
    expect(h.tabs).toEqual([LINK + '#part']);
    expect(h.pages.open).toEqual([{ id: 'pg_1', computer: 'box', port: 5173 }]);
    expect(h.pages.link).toEqual({ id: 'pg_1', url: LINK + '#part' });
    await vi.advanceTimersByTimeAsync(LINK_FOR_MS);
    expect(h.pages.link).toBeNull();
    expect(h.pages.open).toHaveLength(1);
    await h.pages.close('pg_1');
    expect(h.calls.at(-1)).toEqual({ path: '/api/pages/close', body: { id: 'pg_1' } });
    expect(h.pages.open).toEqual([]);
  });

  it('names the page in the way and opens nothing, until it is asked again with its id', async () => {
    const other = { id: 'pg_0', computer: 'box', port: 3000 };
    const h = host({ open: [{ status: 409, body: { error: 'closes', over: other } }, opened] });
    expect(await h.pages.openLink(from)).toEqual(other);
    expect(h.tabs).toEqual([]);
    expect(await h.pages.openLink(from, 'pg_0')).toBeNull();
    expect(h.calls.at(-1)?.body).toMatchObject({ port: 5173, over: 'pg_0' });
    expect(h.tabs).toEqual([LINK + '#part']);
  });

  it('keeps several pages apart: closing one leaves the others, and the same server has one', async () => {
    const second = { body: { id: 'pg_2', link: LINK + '2', computer: 'box', port: 3000 } };
    const again = { body: { ...opened.body, id: 'pg_3' } };
    const h = host({ open: [opened, second, again], close: [new Error('offline'), { status: 204 }] });
    await h.pages.openLink(from);
    await h.pages.openLink({ ...from, url: 'http://localhost:3000/' });
    expect(h.pages.open.map((p) => p.id)).toEqual(['pg_1', 'pg_2']);
    expect(h.pages.link?.id).toBe('pg_2');
    await h.pages.openLink(from);
    expect(h.pages.open.map((p) => p.id)).toEqual(['pg_2', 'pg_3']);
    await h.pages.close('pg_2');
    expect(h.pages.problem?.id).toBe('pg_2');
    await h.pages.close('pg_2');
    expect(h.pages.open.map((p) => p.id)).toEqual(['pg_3']);
    expect(h.pages.problem).toBeNull();
  });

  it('takes port 80 when the link names none', async () => {
    const h = host({ open: [opened] });
    await h.pages.openLink({ ...from, url: 'http://localhost/' });
    expect(h.calls[0].body).toMatchObject({ port: 80, path: '/' });
  });

  it('says why it did not open, and opens no tab', async () => {
    const h = host({ open: [{ status: 409, body: { error: 'port' } }, { status: 500 }, new Error('offline')] });
    expect(await h.pages.openLink(from)).toContain('port cannot be opened');
    expect(await h.pages.openLink(from)).toContain('did not open');
    expect(await h.pages.openLink(from)).toContain('did not answer');
    expect(h.tabs).toEqual([]);
    expect(h.pages.open).toEqual([]);
  });

  it('signs in again when the session ended, once', async () => {
    const h = host({ open: [{ status: 401 }, opened] });
    expect(await h.pages.openLink(from)).toBeNull();
    expect(h.signIn).toHaveBeenCalledOnce();
    const out = host({ open: [{ status: 401, body: { error: 'no-session' } }] });
    expect(await out.pages.openLink(from)).not.toBeNull();
    expect(out.calls).toHaveLength(2);
  });

  it('stays named, with the reason, when Close got no answer', async () => {
    const h = host({ open: [opened], close: [new Error('offline'), { status: 204 }] });
    await h.pages.openLink(from);
    await h.pages.close('pg_1');
    expect(h.pages.open[0]?.id).toBe('pg_1');
    expect(h.pages.problem?.text).toContain('Not closed');
    await h.pages.close('pg_1');
    expect(h.pages.open).toEqual([]);
    expect(h.pages.problem).toBeNull();
  });

  it('notices that the host closed it, and stops asking when no longer watched', async () => {
    const look = (...pages: unknown[]) => ({ body: { available: true, pages } });
    const h = host({ look: [look({ id: 'pg_0', computer: 'box', port: 3000 }), look()] });
    const stop = h.pages.watch();
    await settle();
    expect(h.pages.available).toBe(true);
    expect(h.pages.open[0]?.port).toBe(3000);
    await vi.advanceTimersByTimeAsync(60_000);
    expect(h.pages.open).toEqual([]);
    stop();
    expect(h.pages.available).toBe(false);
    await h.pages.refresh();
    expect(h.pages.available).toBe(false);
  });

  it('offers a page that did not load again, with a new link for the same address', async () => {
    const look = (id: string, loaded: boolean) => ({ body: { available: true, pages: [{ id, computer: 'box', port: 5173, loaded }] } });
    const again = { body: { ...opened.body, id: 'pg_2', link: LINK + '2' } };
    const h = host({
      look: [{ body: { available: true, pages: [] } }, look('pg_1', false), look('pg_1', false), look('pg_1', false), look('pg_2', false), look('pg_2', true)],
      open: [opened, new Error('offline'), again]
    });
    const stop = h.pages.watch();
    await settle();
    await h.pages.openLink(from, 'pg_0');
    await settle();
    // It may still be on its way.
    expect(h.pages.lost).toEqual([]);
    await vi.advanceTimersByTimeAsync(LOAD_MS);
    expect(h.pages.lost).toEqual(['pg_1']);
    await h.pages.openAgain('pg_1');
    expect(h.pages.problem).toEqual({ id: 'pg_1', text: expect.stringContaining('did not answer') });
    await h.pages.openAgain('pg_1');
    expect(h.calls.at(-1)).toEqual(h.calls[0]);
    expect(h.calls[0].body).toMatchObject({ port: 5173, path: '/docs?a=b', over: 'pg_0' });
    expect(h.tabs).toEqual([LINK + '#part', LINK + '2#part']);
    expect(h.pages.lost).toEqual([]);
    await vi.advanceTimersByTimeAsync(LOAD_MS);
    expect(h.pages.open.map((p) => p.id)).toEqual(['pg_2']);
    expect(h.pages.lost).toEqual([]);
    stop();
  });

  it('does not offer a page again that was opened before this visit of the app', async () => {
    const h = host({ look: [{ body: { available: true, pages: [{ id: 'pg_0', computer: 'box', port: 3000, loaded: false }] } }] });
    const stop = h.pages.watch();
    await vi.advanceTimersByTimeAsync(60_000);
    expect(h.pages.open).toHaveLength(1);
    expect(h.pages.lost).toEqual([]);
    await h.pages.openAgain('pg_0');
    expect(h.calls).toEqual([]);
    stop();
  });

  it('an answer from before the page opened does not take it away', async () => {
    const looks: Array<(r: Response) => void> = [];
    const list = (...open: unknown[]) => new Response(JSON.stringify({ available: true, pages: open }));
    const pages = createPhonePage({
      fetch: (path) => path.endsWith('/open')
        ? Promise.resolve(new Response(JSON.stringify(opened.body)))
        : new Promise((done) => looks.push(done)),
      signIn: async () => 'ok',
      openTab: () => {}
    });
    const stop = pages.watch();
    await pages.openLink(from);
    // The one asked by watch(), and the one asked after the page opened.
    expect(looks).toHaveLength(2);
    looks[0](list());
    await settle();
    expect(pages.open.map((p) => p.id)).toEqual(['pg_1']);
    looks[1](list({ id: 'pg_1', computer: 'box', port: 5173 }, { id: 'pg_0', computer: 'box', port: 3000 }));
    await settle();
    expect(pages.open.map((p) => p.id)).toEqual(['pg_1', 'pg_0']);
    stop();
  });

  it('is offered where the host opens pages, for a link whose terminal is known', () => {
    const openLink = vi.fn(async () => null);
    expect(phoneOffer({ available: false, openLink }, from)).toEqual({});
    expect(phoneOffer({ available: true, openLink }, { ...from, processId: null })).toEqual({});
    void phoneOffer({ available: true, openLink }, { processId: 'p1', sessionManagerId: null }).onphone!('http://localhost:1/');
    expect(openLink).toHaveBeenCalledWith({ url: 'http://localhost:1/', processId: 'p1', sessionManagerId: null }, undefined);
  });
});
