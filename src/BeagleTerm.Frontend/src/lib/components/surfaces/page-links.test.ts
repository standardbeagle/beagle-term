import { describe, it, expect, vi, beforeEach } from 'vitest';

const openPage = vi.fn((_req: unknown): Promise<string | null> => Promise.resolve(null));
const openInSystemApp = vi.fn((_url: string): Promise<string | null> => Promise.resolve(null));
vi.mock('$lib/stores/browser-open', () => ({ openPage: (r: unknown) => openPage(r), openInSystemApp: (u: string) => openInSystemApp(u) }));

import { followPageLink, pageLinkTarget, type PageLink } from './page-links';

const link = (href: string, more: Partial<PageLink> = {}): PageLink =>
  ({ href, middle: false, shiftKey: false, ctrlKey: false, metaKey: false, ...more });
const origin = { sessionManagerId: 'sm-1' };

beforeEach(() => {
  openPage.mockClear();
  openInSystemApp.mockClear();
});

describe('pageLinkTarget', () => {
  it('opens web and mail addresses, and says why it opens no other', () => {
    expect(pageLinkTarget(' https://example.com ')).toEqual({ kind: 'web', url: 'https://example.com/' });
    expect(pageLinkTarget('//example.com/a')).toEqual({ kind: 'web', url: 'https://example.com/a' });
    expect(pageLinkTarget('tel:+15550100')).toEqual({ kind: 'app', url: 'tel:+15550100' });
    expect(pageLinkTarget(`https://example.com/${'x'.repeat(9000)}`)).toMatchObject({ kind: 'none', why: expect.stringContaining('longer than') });
    expect(pageLinkTarget('mailto:me@example.com')).toEqual({ kind: 'app', url: 'mailto:me@example.com' });
    for (const href of ['javascript:alert(1)', 'java\nscript:alert(1)', 'data:text/html,x', 'file:///etc/hosts', 'beagle://app/', 'about:blank', 'report.html', '/x', '?q', ''])
      expect(pageLinkTarget(href), href).toMatchObject({ kind: 'none', why: expect.any(String) });
  });
});

describe('followPageLink', () => {
  it('opens where the window opens links, for the host the page came from', async () => {
    await expect(followPageLink(link('http://localhost:5173/'), origin, true)).resolves.toEqual({ opened: true, address: 'http://localhost:5173/' });
    await followPageLink(link('https://example.com/', { middle: true }), origin, true);
    await followPageLink(link('https://example.com/', { ctrlKey: true }), origin, true);
    expect(openPage.mock.calls.map(([r]) => r)).toEqual([
      { ...origin, url: 'http://localhost:5173/' },
      { ...origin, url: 'https://example.com/', target: 'system' },
      { ...origin, url: 'https://example.com/', target: 'system' }
    ]);
  });

  it('says nothing when the user is asked elsewhere what to do with it', async () => {
    await expect(followPageLink(link('http://localhost:5173/'), async () => false, true)).resolves.toBeNull();
  });

  it('opens nothing without an act of the user', async () => {
    await expect(followPageLink(link('https://example.com/'), origin, false)).resolves.toMatchObject({ opened: false, why: expect.any(String) });
    expect(openPage).not.toHaveBeenCalled();
  });

  it('says why an address did not open', async () => {
    openPage.mockResolvedValueOnce('The page could not be opened.');
    await expect(followPageLink(link('https://example.com/'), origin, true))
      .resolves.toEqual({ opened: false, address: 'https://example.com/', why: 'The page could not be opened.' });
    await expect(followPageLink(link('ftp://example.com/x'), origin, true)).resolves.toMatchObject({ opened: false, why: expect.stringContaining('ftp:') });
  });
});
