import { afterEach, describe, expect, it, vi } from 'vitest';
import { computerLinkOf, openOnComputer } from './computer-link';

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

  it('leaves every other link, and this page’s own, alone', () => {
    expect(tapped('<a href="https://example.com/"></a>')).toBeNull();
    expect(tapped('<a href="#path"></a>')).toBeNull();
    expect(tapped('<p><b>x</b></p>')).toBeNull();
    document.body.innerHTML = '<a href="http://127.0.0.1:5000/m/"></a>';
    expect(computerLinkOf(document.querySelector('a'), 'http://127.0.0.1:5000')).toBeNull();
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
