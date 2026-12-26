// @vitest-environment happy-dom
import { afterEach, expect, it, vi } from 'vitest';
import { openOnPhone } from './open-link';

const link = { href: '', middle: false, shiftKey: false, ctrlKey: false, metaKey: false };

afterEach(() => vi.restoreAllMocks());

it("opens a web address in the phone's browser, and says why it cannot open one on the host itself", async () => {
  const open = vi.spyOn(window, 'open').mockReturnValue(null);
  const go = openOnPhone('build');
  expect(await go({ kind: 'web', url: 'http://localhost:5173/' }, link)).toContain('build');
  expect(open).not.toHaveBeenCalled();
  expect(await go({ kind: 'web', url: 'https://example.com/' }, link)).toBeNull();
  expect(open).toHaveBeenCalledExactlyOnceWith('https://example.com/', '_blank', 'noopener,noreferrer');
});

it('has the link sheet ask about an address on the host itself, and about no other', async () => {
  const open = vi.spyOn(window, 'open').mockReturnValue(null);
  const ask = vi.fn();
  const go = openOnPhone('build', ask);
  expect(await go({ kind: 'web', url: 'http://127.0.0.1:5173/a?b=1' }, link)).toBe(false);
  expect(ask).toHaveBeenCalledExactlyOnceWith('http://127.0.0.1:5173/a?b=1');
  expect(open).not.toHaveBeenCalled();
  expect(await go({ kind: 'web', url: 'https://example.com/' }, link)).toBeNull();
  expect(ask).toHaveBeenCalledOnce();
});
