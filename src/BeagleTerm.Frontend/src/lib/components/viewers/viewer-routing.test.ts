import { describe, it, expect } from 'vitest';
import { buildSessionFileUrl } from './viewer-routing';

// The packaged app serves the page from beagle://app/ and answers /session-file through a custom
// scheme handler (PackagedResourceServer). That only works while the URL stays root-relative:
// an absolute http(s) URL would bypass the handler and hit a listener that does not exist.
describe('buildSessionFileUrl', () => {
  it('is root-relative so it resolves against whichever origin served the page', () => {
    const url = buildSessionFileUrl('/a b/c.png', 'sess-1');
    expect(url.startsWith('/session-file?')).toBe(true);
    expect(url).not.toMatch(/^[a-z]+:/i);
  });

  it('round-trips path and session through the query string', () => {
    const url = buildSessionFileUrl('/home/u/a&b=c.txt', 'sess-1');
    const params = new URL(url, 'beagle://app/').searchParams;
    expect(params.get('path')).toBe('/home/u/a&b=c.txt');
    expect(params.get('session')).toBe('sess-1');
  });

  it('omits session when there is none', () => {
    const params = new URL(buildSessionFileUrl('/x', null), 'beagle://app/').searchParams;
    expect(params.has('session')).toBe(false);
  });
});
