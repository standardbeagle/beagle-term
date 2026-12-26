import { afterEach, describe, expect, it, vi } from 'vitest';

const { handlers } = vi.hoisted(() => ({ handlers: new Map<string, (payload: unknown) => void>() }));
vi.mock('./messages', () => ({
  on: (type: string, handler: (payload: unknown) => void) => {
    handlers.set(type, handler);
    return () => handlers.delete(type);
  }
}));

import { remoteLinks, remoteLinkText, type RemoteLink } from './remote-links.svelte';

const NOW = Date.parse('2026-01-05T12:00:00Z');
const link = (over: Partial<RemoteLink>): RemoteLink => ({ host: 'srv01', link: 'up', missing: 0, ...over });
const say = (type: string, remote: unknown) => handlers.get(type)!({ processId: 'p1', remote });

describe('remote links', () => {
  afterEach(() => remoteLinks.reset());

  it('keeps a silence until the computer answers', () => {
    say('process:activity', link({ link: 'silent', silentSince: '2026-01-05T11:59:00Z', silentBecause: 'The network is down.' }));
    const text = remoteLinkText(remoteLinks.of('p1')!, NOW)!;
    expect(text).toMatch(/^No answer from srv01 since .+\. The network is down\. /);
    expect(text).toContain('longer than a minute');
    say('process:activity', link({}));
    expect(remoteLinks.of('p1')).toBeUndefined();
  });

  it('says why a terminal was lost, also after its end', () => {
    say('process:activity', link({ link: 'silent' }));
    say('process:exited', link({ link: 'lost', reason: 'The session there has ended.', missing: 2048 }));
    expect(remoteLinkText(remoteLinks.of('p1')!, NOW))
      .toBe('The terminal on srv01 was lost. The session there has ended. 2.0 KB of its output did not arrive.');
  });

  it('ends a silence with the terminal', () => {
    say('process:activity', link({ link: 'silent' }));
    handlers.get('process:exited')!({ processId: 'p1' });
    expect(remoteLinks.of('p1')).toBeUndefined();
  });

  it('says what is missing while the link is up, and takes nothing else for a link', () => {
    say('process:activity', link({ missing: 6 }));
    expect(remoteLinkText(remoteLinks.of('p1')!, NOW)).toBe('6 B of its output did not arrive.');
    expect(remoteLinkText(link({}), NOW)).toBeNull();
    remoteLinks.reset();
    say('process:activity', undefined);
    say('process:activity', { host: 'srv01', link: 'else' });
    expect(remoteLinks.of('p1')).toBeUndefined();
  });
});
