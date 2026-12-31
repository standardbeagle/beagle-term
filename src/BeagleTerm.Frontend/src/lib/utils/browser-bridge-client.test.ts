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

  describe('when the page is replaced', () => {
    const says = (m: Record<string, unknown>) => ({ __bt: 1, ...m });
    const setup = () => {
      const posted: Record<string, unknown>[] = [];
      const onEvent = vi.fn();
      const client = createBridgeClient((m) => posted.push(m), onEvent);
      const start = (doc: string) => {
        client.handleMessage(says({ event: 'start', doc }));
        return posted.at(-1)!.id as number; // the hello
      };
      return { posted, onEvent, client, start };
    };
    const replaced = /replaced before it answered/;

    it('a command the old page had fails at once, not after its whole time', async () => {
      const { client, start } = setup();
      const p = client.call('eval', {}, 62_000);
      client.handleMessage(says({ got: 1, doc: 'old' }));
      client.handleMessage(says({ got: start('new'), doc: 'new' }));
      await expect(p).rejects.toThrow(replaced);
    });

    it('a command that arrived between the pages fails too', async () => {
      const { client, start } = setup();
      const p = client.call('eval', {}, 62_000);
      client.handleMessage(says({ got: start('new'), doc: 'new' }));
      await expect(p).rejects.toThrow(replaced);
    });

    it('a command the new page has is left to its answer, however early it was sent', async () => {
      const { client, start } = setup();
      const p = client.call('wait_for', {});
      const hello = start('new');
      client.handleMessage(says({ got: 1, doc: 'new' }));
      client.handleMessage(says({ got: hello, doc: 'new' }));
      client.handleMessage(says({ id: 1, ok: true, result: 'there' }));
      await expect(p).resolves.toBe('there');
    });

    it('a wait goes on in the new page, for the time it has left', async () => {
      vi.useFakeTimers();
      const { client, start, posted } = setup();
      const p = client.call('wait_for', { text: 'Saved', timeoutMs: 20_000 }, 22_000);
      client.handleMessage(says({ got: 1, doc: 'old' }));
      await vi.advanceTimersByTimeAsync(5_000);
      client.handleMessage(says({ got: start('new'), doc: 'new' }));
      expect(posted.at(-1)).toMatchObject({ cmd: 'wait_for', args: { text: 'Saved', timeoutMs: 15_000 } });
      // and in the one after that
      client.handleMessage(says({ got: start('third'), doc: 'third' }));
      expect(posted.filter((m) => m.cmd === 'wait_for')).toHaveLength(3);
      client.handleMessage(says({ id: posted.at(-1)!.id, ok: true, result: 'there' }));
      await expect(p).resolves.toBe('there');
    });

    it('a wait that no page answers still ends with its own time', async () => {
      vi.useFakeTimers();
      const { client, start } = setup();
      const caught = client.call('wait_for', { text: 'Saved', timeoutMs: 3_000 }, 5_000).catch((e: Error) => e.message);
      client.handleMessage(says({ got: start('new'), doc: 'new' }));
      await vi.advanceTimersByTimeAsync(5_001);
      expect(await caught).toContain('did not answer "wait_for"');
    });

    it('a command sent after the hello is not judged by it', async () => {
      const { client, start } = setup();
      const hello = start('new');
      const p = client.call('text', {});
      client.handleMessage(says({ got: hello, doc: 'new' }));
      client.handleMessage(says({ id: hello + 1, ok: true, result: 'hi' }));
      await expect(p).resolves.toBe('hi');
    });

    it('a page replaced before it had its hello judges nothing; the next one does', async () => {
      const { client, start } = setup();
      const p = client.call('text', {});
      const settled = vi.fn();
      p.catch(settled);
      const first = start('second');
      const next = start('third');
      client.handleMessage(says({ got: first, doc: 'second' }));
      await Promise.resolve();
      expect(settled).not.toHaveBeenCalled();
      client.handleMessage(says({ got: next, doc: 'third' }));
      await expect(p).rejects.toThrow(replaced);
    });

    it('a hello meant for one page and heard by the next judges nothing', async () => {
      const { client, start } = setup();
      const p = client.call('text', {});
      const first = start('second');
      const next = start('third');
      client.handleMessage(says({ got: 1, doc: 'third' }));
      client.handleMessage(says({ got: first, doc: 'third' }));
      client.handleMessage(says({ got: next, doc: 'third' }));
      client.handleMessage(says({ id: 1, ok: true, result: 'hi' }));
      await expect(p).resolves.toBe('hi');
    });

    it('keeps its own messages to itself', () => {
      const { client, start, onEvent } = setup();
      const hello = start('new');
      expect(client.handleMessage(says({ got: hello, doc: 'new' }))).toBe(true);
      expect(client.handleMessage(says({ id: hello, ok: true, result: { ok: true } }))).toBe(true);
      expect(onEvent).not.toHaveBeenCalled();
    });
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
