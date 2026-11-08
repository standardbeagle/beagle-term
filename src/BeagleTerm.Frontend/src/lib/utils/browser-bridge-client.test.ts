import { describe, it, expect, vi, afterEach } from 'vitest';
import { createBridgeClient, normalizeBrowserAddress, toTargetUrl } from './browser-bridge-client';

afterEach(() => vi.useRealTimers());

describe('bridge client', () => {
  it('settles a call with the reply that carries its own id', async () => {
    const posted: Record<string, unknown>[] = [];
    const client = createBridgeClient((m) => posted.push(m), () => {});
    const a = client.call('text', { selector: 'h1' });
    const b = client.call('html', {});
    expect(posted.map((m) => m.id)).toEqual([1, 2]);

    client.handleMessage({ __bt: 1, id: 2, ok: true, result: { html: '<p/>' } });
    client.handleMessage({ __bt: 1, id: 1, ok: true, result: { text: 'hi' } });

    await expect(a).resolves.toEqual({ text: 'hi' });
    await expect(b).resolves.toEqual({ html: '<p/>' });
    expect(posted[0]).toMatchObject({ __bt: 1, cmd: 'text', args: { selector: 'h1' } });
  });

  it('rejects with the page error message', async () => {
    const client = createBridgeClient(() => {}, () => {});
    const p = client.call('click', {});
    client.handleMessage({ __bt: 1, id: 1, ok: false, error: 'no element matches #x' });
    await expect(p).rejects.toThrow('no element matches #x');
  });

  it('ignores messages that are not the bridge protocol, and replies nobody awaits', () => {
    const client = createBridgeClient(() => {}, () => {});
    expect(client.handleMessage({ hello: 1 })).toBe(false);
    expect(client.handleMessage(null)).toBe(false);
    expect(client.handleMessage({ __bt: 1, id: 99, ok: true })).toBe(true);
  });

  it('routes unsolicited events to the handler', () => {
    const onEvent = vi.fn();
    const client = createBridgeClient(() => {}, onEvent);
    client.handleMessage({ __bt: 1, event: 'url', url: 'http://p/x', title: 'T' });
    expect(onEvent).toHaveBeenCalledWith({ event: 'url', url: 'http://p/x', title: 'T' });
  });

  it('times out a page that never answers', async () => {
    vi.useFakeTimers();
    const client = createBridgeClient(() => {}, () => {});
    const p = client.call('eval', {}, 1000);
    const caught = p.catch((e: Error) => e.message);
    await vi.advanceTimersByTimeAsync(1001);
    expect(await caught).toContain('did not answer "eval"');
    // A late reply is harmless.
    expect(client.handleMessage({ __bt: 1, id: 1, ok: true })).toBe(true);
  });

  it('fails waiting calls on dispose', async () => {
    const client = createBridgeClient(() => {}, () => {});
    const p = client.call('text', {});
    client.dispose('The panel was closed');
    await expect(p).rejects.toThrow('The panel was closed');
  });

  it('rejects when the frame cannot be posted to', async () => {
    const client = createBridgeClient(() => { throw new Error('not showing'); }, () => {});
    await expect(client.call('text', {})).rejects.toThrow('not showing');
  });
});

describe('toTargetUrl', () => {
  const base = 'http://127.0.0.1:50000';
  const target = 'http://localhost:3000';
  it('maps proxy addresses back to the real origin', () => {
    expect(toTargetUrl(`${base}/a/b?c=1#d`, base, target)).toBe('http://localhost:3000/a/b?c=1#d');
    expect(toTargetUrl(base, base, target)).toBe(target);
  });
  it('leaves other addresses alone, including look-alike hosts', () => {
    expect(toTargetUrl('https://example.com/x', base, target)).toBe('https://example.com/x');
    expect(toTargetUrl('http://127.0.0.1:500001/x', base, target)).toBe('http://127.0.0.1:500001/x');
  });
});

describe('normalizeBrowserAddress', () => {
  it.each([
    ['localhost:5173', 'http://localhost:5173'],
    ['  example.com/docs ', 'http://example.com/docs'],
    ['https://example.com/', 'https://example.com/'],
    ['http://127.0.0.1:3000/x', 'http://127.0.0.1:3000/x']
  ])('%s -> %s', (input, expected) => {
    expect(normalizeBrowserAddress(input)).toBe(expected);
  });

  it('answers null for nothing', () => {
    expect(normalizeBrowserAddress('   ')).toBeNull();
  });
});
