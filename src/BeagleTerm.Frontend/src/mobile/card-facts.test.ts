import { beforeEach, describe, expect, it } from 'vitest';
import { hostIdentity } from '$lib/stores/host-identity.svelte';
import { hostNames } from '$lib/stores/host-names.svelte';
import { hostLabelOf } from '$lib/utils/host-name';
import { cardLooks } from './card-facts';
import type { TerminalActivity } from './inbox-model';

/** A terminal as the phone holds it: an agent in `web-api`, on `hostKey`. */
function terminal(processId: string, hostKey: string): TerminalActivity {
  return {
    processId, sessionManagerId: null, hostKey, via: null, state: 'working', background: false, evidence: null,
    title: null, agent: 'claude', lastOutputAt: null, outcome: null, since: 0,
    project: { key: 'origin:web-api', name: 'web-api', branch: 'main' }, folder: null, pane: null, startedAt: null,
    program: 'claude'
  };
}

const REMOTE = 'beagle@buildhost2:22';

beforeEach(() => {
  hostNames.reset();
  hostIdentity.reset();
  // The remote computer's own name is a system hostname; the user reaches it by the alias `buildhost2`.
  hostIdentity.learn(REMOTE, 'devbox-7f3a');
  hostIdentity.learn('local', 'basebox');
});

const look = (cards: TerminalActivity[]) => cardLooks(cards, () => ({ name: null, desktop: 'Work' }), (key) => hostLabelOf(key));

describe('phone cards name a host only when it tells the user something', () => {
  it('a list where every card is on one host shows no host label', () => {
    const looks = look([terminal('a', REMOTE), terminal('b', REMOTE)]);
    for (const l of looks.values()) {
      expect(l.identity.host).toBeNull();
      expect(JSON.stringify(l.identity)).not.toContain('buildhost2');
    }
  });

  it('a mixed list shows one alias chip on each remote card, none on this computer\'s', () => {
    const looks = look([terminal('a', 'local'), terminal('b', REMOTE)]);
    expect(looks.get('a')!.identity.host).toBeNull();
    expect(looks.get('b')!.identity.host).toBe('buildhost2');
    // The host is said once, as the chip: never also on the second line.
    expect(looks.get('b')!.identity.secondary).not.toContain('buildhost2');
  });

  it('never shows the system hostname where an alias exists', () => {
    const looks = look([terminal('a', 'local'), terminal('b', REMOTE)]);
    for (const l of looks.values()) {
      const text = JSON.stringify(l.identity);
      expect(text).not.toContain('devbox-7f3a');
      expect(text).not.toContain('basebox');
    }
  });
});
