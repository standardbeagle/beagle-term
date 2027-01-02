import { beforeEach, describe, expect, it, vi } from 'vitest';

const h = vi.hoisted(() => ({
  rows: new Map<string, string>(),
  down: false,
  asked: [] as string[],
}));

vi.mock('$lib/stores/messages', () => ({
  send: (type: string, p: { key: string; value: string }) => {
    if (type !== 'ui:pref:set') throw new Error(`unexpected ${type}`);
    if (!h.down) h.rows.set(p.key, p.value);
  },
  on: vi.fn(() => () => {}),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (type: string, p: { key: string; prefix: string }) => {
    h.asked.push(type);
    if (h.down) return { ok: false, error: { code: 'timeout', message: 'no answer' } };
    if (type === 'ui:pref:get') return { ok: true, value: { key: p.key, value: h.rows.get(p.key) ?? null } };
    if (type === 'ui:pref:delete') return { ok: true, value: { key: p.key, gone: h.rows.delete(p.key) } };
    const prefs = [...h.rows].filter(([key]) => key.startsWith(p.prefix)).map(([key, value]) => ({ key, value, deleted: false }));
    return { ok: true, value: { prefs, maxSeq: 0 } };
  }
}));

import { browserClipboard, clipboardRead, siteOf } from './browser-clipboard.svelte';

const PROXY = 'http://127.0.0.1:40001';
let n = 0;
let page: { id: string; proxyBase: string; targetOrigin: string };
const clipboard = vi.fn(async () => 'copied');
const read = (pressed = true, origin = page.proxyBase) => browserClipboard.read(page, origin, pressed, clipboard);

beforeEach(() => {
  h.rows.clear();
  h.down = false;
  h.asked.length = 0;
  clipboard.mockReset();
  clipboard.mockResolvedValue('copied');
  page = { id: `p${++n}`, proxyBase: PROXY, targetOrigin: 'https://one.example' };
});

describe('a page that reads the clipboard', () => {
  it('is refused, the clipboard is not touched, and the panel says which site it was', async () => {
    expect(await read()).toBeNull();
    expect(clipboard).not.toHaveBeenCalled();
    expect(browserClipboard.ask(page.id)).toEqual({ site: 'https://one.example', state: 'asked' });
  });

  it('gets the text once the user allowed its site, and the bar goes', async () => {
    await read();
    await browserClipboard.allow(page.id, 'https://one.example');
    expect(browserClipboard.ask(page.id)?.state).toBe('allowed');
    expect(await read()).toBe('copied');
    expect(browserClipboard.ask(page.id)).toBeNull();
  });

  it('on another scheme, port or host is another site', async () => {
    await browserClipboard.allow(page.id, 'https://one.example');
    for (const other of ['http://one.example', 'https://one.example:8443', 'https://sub.one.example', 'https://two.example']) {
      page.targetOrigin = other;
      expect(await read(), other).toBeNull();
    }
    expect(clipboard).not.toHaveBeenCalled();
  });

  it('is believed only on the origin the panel shows now, and nothing is asked for another', async () => {
    await browserClipboard.allow(page.id, 'https://one.example');
    h.asked.length = 0;
    expect(await read(true, 'http://127.0.0.1:40002')).toBeNull();
    expect(await read(true, 'null')).toBeNull();
    expect(h.asked).toEqual([]);
    expect(browserClipboard.ask(page.id)).toBeNull();
  });

  it('gets nothing when the yes cannot be looked up', async () => {
    await browserClipboard.allow(page.id, 'https://one.example');
    h.down = true;
    expect(await read()).toBeNull();
    expect(clipboard).not.toHaveBeenCalled();
  });

  it('gets nothing when the panel moved on meanwhile, be it to a site on the same port', async () => {
    await browserClipboard.allow(page.id, 'https://one.example');
    for (const move of [() => { page.targetOrigin = 'https://two.example'; }, () => { page.proxyBase = 'http://127.0.0.1:40002'; }]) {
      page = { ...page, proxyBase: PROXY, targetOrigin: 'https://one.example' };
      clipboard.mockImplementation(async () => { move(); return 'copied'; });
      expect(await read()).toBeNull();
    }
  });

  it('is refused when the window cannot read, and the error stays here', async () => {
    await browserClipboard.allow(page.id, 'https://one.example');
    clipboard.mockRejectedValue(new Error('not focused'));
    expect(await read()).toBeNull();
  });

  it('that asks many times at once costs one look', async () => {
    await Promise.all([read(), read(), read()]);
    expect(h.asked).toEqual(['ui:pref:get']);
  });
});

describe('the bar', () => {
  it('stays away after "not now" until the user presses something in the page', async () => {
    await read();
    browserClipboard.closeBar(page.id);
    await read(false);
    expect(browserClipboard.ask(page.id)).toBeNull();
    await read(true);
    expect(browserClipboard.ask(page.id)?.state).toBe('asked');
  });

  it('allows the site it names, also when the panel has moved on', async () => {
    await read();
    page.proxyBase = 'http://127.0.0.1:40002';
    page.targetOrigin = 'https://two.example';
    await browserClipboard.allow(page.id, browserClipboard.ask(page.id)!.site);
    expect([...h.rows.keys()]).toEqual(['browser.clipboard.https://one.example']);
    expect(await read()).toBeNull();
  });

  it('says so when the yes was not stored', async () => {
    await read();
    h.down = true;
    await browserClipboard.allow(page.id, 'https://one.example');
    expect(browserClipboard.ask(page.id)?.state).toBe('not-saved');
  });
});

describe('the allowed sites', () => {
  it('are listed, and one taken back reads no more', async () => {
    await browserClipboard.allow(page.id, 'https://one.example');
    await browserClipboard.allow(page.id, 'https://two.example');
    expect(await browserClipboard.refresh()).toBe(true);
    expect(browserClipboard.sites).toEqual(['https://one.example', 'https://two.example']);
    expect(await browserClipboard.remove('https://one.example')).toBe(true);
    expect(browserClipboard.sites).toEqual(['https://two.example']);
    expect(await read()).toBeNull();
  });

  it('stay listed when taking one back was not stored', async () => {
    await browserClipboard.allow(page.id, 'https://one.example');
    await browserClipboard.refresh();
    h.down = true;
    expect(await browserClipboard.remove('https://one.example')).toBe(false);
    expect(browserClipboard.sites).toEqual(['https://one.example']);
    expect(await browserClipboard.refresh()).toBe(false);
  });
});

it('a site is scheme, host and port: no name or password, no default port', () => {
  expect(siteOf('https://me:secret@One.example:443')).toBe('https://one.example');
  expect(siteOf('http://localhost:5173')).toBe('http://localhost:5173');
});

it('only the bridge\'s own message is a read', () => {
  expect(clipboardRead({ __bt: 1, event: 'clipboard', ask: 3, pressed: true })).toEqual({ ask: 3, pressed: true });
  expect(clipboardRead({ __bt: 1, event: 'clipboard', ask: 3, pressed: 'yes' })).toEqual({ ask: 3, pressed: false });
  for (const other of [null, 'clipboard', {}, { event: 'clipboard', ask: 3 }, { __bt: 1, event: 'ready' }, { __bt: 1, event: 'clipboard', ask: '3' }]) {
    expect(clipboardRead(other)).toBeNull();
  }
});
