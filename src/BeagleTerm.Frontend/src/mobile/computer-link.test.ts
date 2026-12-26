// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { computerLinkOf, computerOffer, linkRouteOf, openOnComputer } from './computer-link';

afterEach(() => { document.body.innerHTML = ''; });

const tapped = (html: string) => {
  document.body.innerHTML = html;
  return computerLinkOf(document.querySelector('b') ?? document.querySelector('a'), 'https://box.example');
};

describe('a tapped link to a page on the computer', () => {
  it('names the terminal and host it is from', () => {
    expect(tapped('<section data-link-process="p1" data-link-route="host:me@box:22"><a href="http://localhost:5173/a"><b>x</b></a></section>'))
      .toEqual({ url: 'http://localhost:5173/a', processId: 'p1', sessionManagerId: 'host:me@box:22' });
    expect(tapped('<a href="http://127.0.0.1:80/"></a>')).toMatchObject({ processId: null, sessionManagerId: null });
  });

  it('takes its route from the first id that names another computer', () => {
    expect(linkRouteOf(undefined, 'sm-1', 'host:me@box:22', 'host:me@other:22')).toBe('host:me@box:22');
    expect(linkRouteOf(null, undefined)).toBeUndefined();
  });

  it('leaves every other link, and this page’s own, alone', () => {
    expect(tapped('<a href="https://example.com/"></a>')).toBeNull();
    expect(tapped('<p><b>x</b></p>')).toBeNull();
    document.body.innerHTML = '<a href="http://127.0.0.1:5000/m/"></a>';
    expect(computerLinkOf(document.querySelector('a'), 'http://127.0.0.1:5000')).toBeNull();
    document.body.innerHTML = '<a href="#path"></a>';
    expect(computerLinkOf(document.querySelector('a'), location.origin)).toBeNull();
  });

  it('is offered to a phone that may respond, for a link whose terminal is known', () => {
    const transport = { request: vi.fn() } as never;
    const from = { processId: 'p1', sessionManagerId: null };
    expect(computerOffer(transport, from, ['observe', 'respond']).oncomputer).toBeTypeOf('function');
    const looking = computerOffer(transport, from, ['observe']);
    expect(looking.oncomputer).toBeUndefined();
    expect(looking.computerWhy).toContain('may only look');
    expect(computerOffer(transport, { ...from, processId: null }, ['observe', 'respond'])).toEqual({});
  });

  it('does not say it stayed closed when no answer came', async () => {
    const silent = { request: async () => ({ ok: false, error: { code: 'timeout', message: 'x' } }) };
    expect(await openOnComputer(silent as never, { url: 'http://localhost:1/', processId: 'p1', sessionManagerId: null })).toContain('may have opened');
  });

  it('is handed to the window that holds the terminal, and a refusal is said', async () => {
    const link = { url: 'http://localhost:1/', processId: 'p1', sessionManagerId: null };
    const request = vi.fn(async () => ({ ok: true, value: {} }));
    expect(await openOnComputer({ request } as never, link)).toBeNull();
    expect(request).toHaveBeenCalledExactlyOnceWith('process:open-url', { url: link.url, processId: 'p1' });
    const refused = { request: async () => ({ ok: false, error: { message: 'No BeagleTerm window is attached to open the address' } }) };
    expect(await openOnComputer(refused as never, link)).toBe('Not opened: No BeagleTerm window is attached to open the address');
  });
});
