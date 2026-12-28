import { describe, expect, it, vi } from 'vitest';
import { createPages, loadPostPage, parsePageRef, postPageKey, type PageRequest } from './pages';

const HASH = 'a'.repeat(64);
const html = '<h1>Café</h1>'.repeat(50);
const bytes = new TextEncoder().encode(html);

/** A host that gives `size` bytes at a time. */
function host(size: number, over: (offset: number) => Record<string, unknown> | null = () => null): PageRequest {
  return vi.fn(async (_method: string, payload: Record<string, unknown>) => {
    const offset = payload.offset as number;
    const data = btoa(String.fromCharCode(...bytes.slice(offset, offset + size)));
    return { ok: true as const, value: { offset, bytes: bytes.length, data, ...over(offset) } };
  }) as unknown as PageRequest;
}

describe('pages', () => {
  it('puts a page together from its parts, a character split between two of them included', async () => {
    const request = host(7);
    const progress: number[] = [];
    const got = await createPages().load({ hash: HASH, bytes: bytes.length }, 'sm-1', request, (n) => progress.push(n));
    expect(got).toEqual({ html });
    expect(progress.at(-1)).toBe(bytes.length);
    expect(request).toHaveBeenNthCalledWith(2, 'page:read', { sessionManagerId: 'sm-1', hash: HASH, offset: 7 });
  });

  it('reads a page once, for two that ask together and for one that asks later', async () => {
    const pages = createPages();
    const request = host(1000);
    const ref = { hash: HASH, bytes: bytes.length };
    await Promise.all([pages.load(ref, null, request), pages.load(ref, null, request)]);
    await pages.load(ref, null, request);
    expect(request).toHaveBeenCalledTimes(1);
  });

  it('says why a page could not be read, keeps no part of it, and reads it again when asked again', async () => {
    const pages = createPages();
    const ref = { hash: HASH, bytes: bytes.length };
    const gone: PageRequest = async () => ({ ok: false, error: { message: 'That page is no longer on this host' } }) as never;
    expect(await pages.load(ref, null, gone)).toEqual({ error: 'That page is no longer on this host' });
    expect(await pages.load(ref, null, host(100, () => ({ data: '' })))).toEqual({ error: 'The page did not arrive whole.' });
    expect(pages.size).toBe(0);
    expect(await pages.load(ref, null, host(100))).toEqual({ html });
  });

  it('goes on with the part it was at when the connection comes back, and gives up on one that does not', async () => {
    let away = 3;
    const good = host(400);
    const offsets: number[] = [];
    const lost = { ok: false, error: { code: 'disconnected', message: 'The connection was lost.' } } as never;
    const request = (async (method: string, payload: Record<string, unknown>) => {
      if (payload.offset === 400 && away-- > 0) return lost;
      offsets.push(payload.offset as number);
      return good(method, payload);
    }) as PageRequest;
    const pause = vi.fn(async () => {});
    const ref = { hash: HASH, bytes: bytes.length };
    expect(await createPages(undefined, pause).load(ref, null, request)).toEqual({ html });
    expect(offsets).toEqual([0, 400]);
    expect(pause).toHaveBeenCalledTimes(3);
    expect(await createPages(undefined, pause).load(ref, null, async () => lost)).toEqual({ error: 'The connection was lost.' });
  });

  it('keeps the pages used last, up to its bound', async () => {
    const pages = createPages({ kept: bytes.length * 2 });
    const request = host(1000);
    for (const c of ['a', 'b', 'a', 'c', 'a']) await pages.load({ hash: c.repeat(64), bytes: bytes.length }, null, request);
    expect(pages.size).toBe(2);
    expect(request).toHaveBeenCalledTimes(3);
  });

  it('takes only a name a host gives', () => {
    expect(parsePageRef({ hash: HASH, bytes: 5 })).toEqual({ hash: HASH, bytes: 5 });
    for (const bad of [null, {}, { hash: 'x', bytes: 5 }, { hash: HASH, bytes: 0 }, { hash: HASH, bytes: 1e9 }]) expect(parsePageRef(bad)).toBeNull();
  });
});

describe("a post's page", () => {
  const at = { updatedAt: '2026-12-24T10:00:00Z' };
  const own = { id: 'n-1', hasHtml: true, page: { hash: HASH, bytes: bytes.length }, surface: null, ...at };
  const asked = (data: Record<string, unknown> | null) =>
    ({ ...own, hasHtml: false, page: null, surface: { hasPage: true, page: { hash: HASH, bytes: bytes.length }, data } });

  it('is named by its content, or by the post on a host that names none', () => {
    expect(postPageKey(own)).toBe(HASH);
    expect(postPageKey({ ...own, page: null })).toContain('n-1');
    expect(postPageKey({ ...own, hasHtml: false })).toBeNull();
    expect(postPageKey(asked({}))).toBe(HASH);
  });

  it('is not the one an interview sends for a window that cannot draw it, but is the report beside it', () => {
    expect(postPageKey(asked({ app: 'interview' }))).toBeNull();
    expect(postPageKey(asked({ app: 'interview', report: true }))).toBe(HASH);
  });

  it('is taken whole from a host that does not send parts', async () => {
    const request = vi.fn(async () => ({ ok: true as const, value: { notice: { html } } })) as unknown as PageRequest;
    expect(await loadPostPage({ ...own, page: null }, 'sm-1', 'notice:get', request)).toEqual({ html });
    expect(request).toHaveBeenCalledWith('notice:get', { sessionManagerId: 'sm-1', id: 'n-1' });
  });

  it('asks what a closed post in a list was: a stand-in page is none to read', async () => {
    const request = vi.fn(async () => ({ ok: true as const, value: { post: { surface: { data: { app: 'interview', html } } } } })) as unknown as PageRequest;
    expect(await loadPostPage(asked(null), null, 'post:get', request)).toEqual({ none: true });
  });
});
