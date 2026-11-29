import { describe, expect, it, vi } from 'vitest';
import {
  MAX_DETAIL_CHARS, WindowCommandError, normaliseHost, runWindowCall, subscribeWindowCalls,
  type WindowCall, type WindowDomain, type WindowResult
} from './window-calls';

const domains: Record<string, WindowDomain> = {
  editor: {
    open: (args, ctx) => ({ path: args.path, host: ctx.host, caller: ctx.callerProcessId }),
    nothing: () => undefined,
    dirty: () => { throw new WindowCommandError('dirty', 'unsaved changes to a.txt'); },
    bare: () => { throw new WindowCommandError('busy'); },
    long: () => { throw new WindowCommandError('invalid', 'x'.repeat(500)); },
    crash: () => { throw new Error('C:\\secret\\path exploded'); },
    later: async () => { await Promise.resolve(); return { done: true }; }
  }
};

describe('window:call registry', () => {
  it('answers an unknown domain or verb as unsupported, echoing the correlation id', async () => {
    const a = await runWindowCall(domains, { correlationId: 'c1', domain: 'nope', cmd: 'open' });
    expect(a).toMatchObject({ correlationId: 'c1', ok: false, reason: 'unsupported' });
    const b = await runWindowCall(domains, { correlationId: 'c2', domain: 'editor', cmd: 'explode' });
    expect(b).toMatchObject({ correlationId: 'c2', ok: false, reason: 'unsupported' });
  });

  it('never treats an inherited property as a verb', async () => {
    const r = await runWindowCall(domains, { correlationId: 'c', domain: 'editor', cmd: 'toString' });
    expect(r).toMatchObject({ ok: false, reason: 'unsupported' });
    const d = await runWindowCall(domains, { correlationId: 'c', domain: '__proto__', cmd: 'open' });
    expect(d).toMatchObject({ ok: false, reason: 'unsupported' });
  });

  it('passes args and the normalised context, and returns the result', async () => {
    const r = await runWindowCall(domains, {
      correlationId: 'c3', domain: 'editor', cmd: 'open', args: { path: '/a' }, callerProcessId: 'p1', host: null
    });
    expect(r).toEqual({ correlationId: 'c3', ok: true, result: { path: '/a', host: 'local', caller: 'p1' } });
    const s = await runWindowCall(domains, { correlationId: 'c4', domain: 'editor', cmd: 'open', host: 'user@box:22', callerProcessId: '' });
    expect(s).toMatchObject({ ok: true, result: { host: 'user@box:22', caller: null } });
  });

  it('answers an empty result as an object, and awaits async handlers', async () => {
    expect(await runWindowCall(domains, { correlationId: 'c', domain: 'editor', cmd: 'nothing' }))
      .toEqual({ correlationId: 'c', ok: true, result: {} });
    expect(await runWindowCall(domains, { correlationId: 'c', domain: 'editor', cmd: 'later' }))
      .toEqual({ correlationId: 'c', ok: true, result: { done: true } });
  });

  it('maps a WindowCommandError to its reason and detail', async () => {
    expect(await runWindowCall(domains, { correlationId: 'c', domain: 'editor', cmd: 'dirty' }))
      .toEqual({ correlationId: 'c', ok: false, reason: 'dirty', detail: 'unsaved changes to a.txt' });
    expect(await runWindowCall(domains, { correlationId: 'c', domain: 'editor', cmd: 'bare' }))
      .toEqual({ correlationId: 'c', ok: false, reason: 'busy' });
    const long = await runWindowCall(domains, { correlationId: 'c', domain: 'editor', cmd: 'long' });
    expect(long.ok === false && long.detail!.length).toBe(MAX_DETAIL_CHARS);
  });

  it('never forwards an unexpected exception message', async () => {
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
    const r = await runWindowCall(domains, { correlationId: 'c', domain: 'editor', cmd: 'crash' });
    expect(r).toMatchObject({ ok: false, reason: 'failed' });
    expect(JSON.stringify(r)).not.toContain('secret');
    warn.mockRestore();
  });

  it('normalises the host', () => {
    expect(normaliseHost(undefined)).toBe('local');
    expect(normaliseHost('')).toBe('local');
    expect(normaliseHost('local')).toBe('local');
    expect(normaliseHost('wsl:Ubuntu')).toBe('wsl:Ubuntu');
    // The backend stamps a call with the host's URI; terminals are keyed by connection key.
    expect(normaliseHost('workspace://alice@myhost:22')).toBe('alice@myhost:22');
    expect(normaliseHost('wsl://Ubuntu')).toBe('Ubuntu');
  });
});

describe('subscribeWindowCalls', () => {
  function harness() {
    let handler: ((p: WindowCall) => void) | null = null;
    const sent: WindowResult[] = [];
    const afterEach = vi.fn();
    const off = vi.fn();
    const unsubscribe = subscribeWindowCalls(domains, {
      on: (type, h) => { expect(type).toBe('window:call'); handler = h; return off; },
      send: (type, p) => { expect(type).toBe('window:callResult'); sent.push(p); },
      afterEach
    });
    return { fire: (p: WindowCall) => handler!(p), sent, afterEach, unsubscribe, off };
  }

  it('answers each call once with its own correlation id, flushing first', async () => {
    const h = harness();
    h.fire({ correlationId: 'a', domain: 'editor', cmd: 'open', args: { path: '/x' } });
    h.fire({ correlationId: 'b', domain: 'nope', cmd: 'x' });
    await vi.waitFor(() => expect(h.sent).toHaveLength(2));
    expect(h.sent.map((s) => s.correlationId).sort()).toEqual(['a', 'b']);
    expect(h.afterEach).toHaveBeenCalledTimes(2);
  });

  it('drops a call without a correlation id', async () => {
    const h = harness();
    h.fire({ domain: 'editor', cmd: 'open' });
    h.fire({ correlationId: '', domain: 'editor', cmd: 'open' });
    h.fire({ correlationId: null, domain: 'editor', cmd: 'open' });
    await new Promise((r) => setTimeout(r, 0));
    expect(h.sent).toHaveLength(0);
  });

  it('returns the bus unsubscribe', () => {
    const h = harness();
    h.unsubscribe();
    expect(h.off).toHaveBeenCalled();
  });
});
