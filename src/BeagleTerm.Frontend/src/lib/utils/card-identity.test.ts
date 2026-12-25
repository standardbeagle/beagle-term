import { describe, expect, it } from 'vitest';
import {
  cardAccessibleName,
  cardAgent,
  cardIdentity,
  chosenName,
  disambiguators,
  middleTruncate,
  type CardFacts
} from './card-identity';
import { hostWorthShowing } from './card-identity';
import { resolveFormats, useFormats } from '$lib/utils/formats.svelte';

useFormats(resolveFormats({ locale: 'en-US', hourCycle: 'h23' }));

const at = (h: number, m: number, s = 0) => new Date(2026, 11, 11, h, m, s).getTime();

function facts(over: Partial<CardFacts> = {}): CardFacts {
  return {
    project: null, branch: null, folder: null, agent: null, host: 'This PC',
    desktop: null, given: null, pane: null, startedAt: null, ...over
  };
}

describe('cardIdentity', () => {
  it('a terminal in a repository leads with the project and its branch, then the agent', () => {
    const id = cardIdentity(facts({ project: 'beagle-term', branch: 'feat/cards', agent: 'claude', desktop: 'Desktop 2' }));
    expect(id.lead).toBe('beagle-term');
    expect(id.leadKind).toBe('project');
    expect(id.branch).toBe('feat/cards');
    expect(id.agent).toMatchObject({ key: 'claude', label: 'Claude Code' });
    expect(id.host).toBe('This PC');
    expect(id.secondary).toEqual(['Desktop 2']);
  });

  it('a terminal in no repository leads with its folder label, and never a branch', () => {
    const id = cardIdentity(facts({ folder: 'scratch/notes', branch: 'main' }));
    expect(id.lead).toBe('scratch/notes');
    expect(id.leadKind).toBe('folder');
    expect(id.branch).toBeNull();
    expect(id.agent).toMatchObject({ key: null, label: 'Shell' });
  });

  it('a terminal with no folder at all says so rather than borrowing a name', () => {
    expect(cardIdentity(facts({ agent: 'claude' }))).toMatchObject({ lead: 'No folder', leadKind: 'none' });
  });

  it('a renamed terminal is headed by the user’s name, with host and desktop on its second line', () => {
    const id = cardIdentity(facts({ project: 'web', agent: 'claude', desktop: 'Work', given: 'API refactor' }));
    expect(id.headline).toBe('API refactor');
    expect(id.lead).toBe('web');
    expect(id.context).toBe('web · Claude Code');
    expect(id.host).toBe('This PC');
    expect(id.secondary).toEqual(['Work']);
  });

  it('a remote terminal names its host', () => {
    const id = cardIdentity(facts({ project: 'web', agent: 'codex', host: 'buildhost (WSL Ubuntu)' }));
    expect(id.host).toBe('buildhost (WSL Ubuntu)');
    expect(id.agent.label).toBe('Codex');
  });
});

describe('cardAgent', () => {
  it('names each agent kind the daemon reports the way the dock does, and a plain terminal "Shell"', () => {
    expect(cardAgent('claude').label).toBe('Claude Code');
    expect(cardAgent('agy').label).toBe('Antigravity');
    expect(cardAgent('copilot').label).toBe('Copilot');
    expect(cardAgent('acp').label).toBe('ACP agent');
    expect(cardAgent('Claude ')).toMatchObject({ key: 'claude' });
    expect(cardAgent(null)).toMatchObject({ key: null, label: 'Shell', color: null });
    expect(cardAgent('')).toMatchObject({ label: 'Shell' });
    // A name the faces do not know still gets one of its own, never "Shell".
    expect(cardAgent('newagent')).toMatchObject({ key: 'newagent', label: 'newagent' });
  });

  it('a terminal running no agent names its program, unless that program is a shell', () => {
    expect(cardAgent(null, 'node idle.js')).toMatchObject({ key: null, label: 'node', color: null });
    expect(cardAgent(null, 'C:\\tools\\htop.exe')).toMatchObject({ label: 'htop' });
    expect(cardAgent(null, 'bash')).toMatchObject({ label: 'Shell' });
    expect(cardAgent(null, 'pwsh -NoLogo')).toMatchObject({ label: 'Shell' });
    expect(cardAgent(null, null)).toMatchObject({ label: 'Shell' });
    // An agent outranks the program it runs under.
    expect(cardAgent('claude', 'node')).toMatchObject({ label: 'Claude Code' });
  });
});

describe('chosenName', () => {
  it('is the name a user gave, never the program or a spawn default', () => {
    expect(chosenName('API refactor', 'claude')).toBe('API refactor');
    expect(chosenName('claude', 'claude')).toBeNull();
    expect(chosenName('node idle.js', 'node idle.js')).toBeNull();
    expect(chosenName('Terminal', 'pwsh')).toBeNull();
    expect(chosenName(null, 'pwsh')).toBeNull();
    // Where the name came from decides when the layout recorded it.
    expect(chosenName('claude --resume', 'claude', 'user')).toBe('claude --resume');
    expect(chosenName('Deploy', 'pwsh', 'auto')).toBeNull();
    expect(chosenName('cdsp -c', 'claude')).toBeNull();
  });
});

describe('disambiguators', () => {
  it('cards that already differ get nothing extra', () => {
    const tell = disambiguators([
      { id: 'a', facts: facts({ project: 'web', agent: 'claude' }) },
      { id: 'b', facts: facts({ project: 'api', agent: 'claude' }) },
      { id: 'c', facts: facts({ project: 'web', agent: 'agy' }) },
      { id: 'd', facts: facts({ project: 'web', agent: 'claude', branch: 'fix/x' }) },
      { id: 'e', facts: facts({ project: 'web', agent: 'claude', desktop: 'Other' }) }
    ]);
    expect(tell.size).toBe(0);
  });

  it('the same project and agent twice: the pane tells them apart when both are panes', () => {
    const tell = disambiguators([
      { id: 'a', facts: facts({ project: 'web', agent: 'claude', pane: '%1', startedAt: at(9, 0) }) },
      { id: 'b', facts: facts({ project: 'web', agent: 'claude', pane: '%4', startedAt: at(9, 0) }) }
    ]);
    expect(tell.get('a')).toBe('pane %1');
    expect(tell.get('b')).toBe('pane %4');
  });

  it('else when each started, to the minute, or to the second when minutes are the same', () => {
    const byMinute = disambiguators([
      { id: 'a', facts: facts({ project: 'web', agent: 'claude', startedAt: at(9, 5, 10) }) },
      { id: 'b', facts: facts({ project: 'web', agent: 'claude', startedAt: at(14, 2, 10) }) }
    ]);
    expect(byMinute.get('a')).toBe('started 09:05');
    expect(byMinute.get('b')).toBe('started 14:02');
    const bySecond = disambiguators([
      { id: 'a', facts: facts({ project: 'web', agent: 'claude', startedAt: at(14, 2, 7) }) },
      { id: 'b', facts: facts({ project: 'web', agent: 'claude', startedAt: at(14, 2, 31) }) }
    ]);
    expect(bySecond.get('a')).toBe('started 14:02:07');
    expect(bySecond.get('b')).toBe('started 14:02:31');
  });

  it('else their order of starting, so two cards never read the same', () => {
    const tell = disambiguators([
      { id: 'z', facts: facts({ project: 'web', agent: 'claude', startedAt: at(9, 0) }) },
      { id: 'y', facts: facts({ project: 'web', agent: 'claude', startedAt: null }) },
      { id: 'x', facts: facts({ project: 'web', agent: 'claude', startedAt: at(8, 0) }) }
    ]);
    expect([tell.get('x'), tell.get('z'), tell.get('y')]).toEqual(['#1', '#2', '#3']);
  });

  it('only the cards that collide are marked', () => {
    const tell = disambiguators([
      { id: 'a', facts: facts({ project: 'web', agent: 'claude', startedAt: at(9, 0) }) },
      { id: 'b', facts: facts({ project: 'web', agent: 'claude', startedAt: at(10, 0) }) },
      { id: 'c', facts: facts({ project: 'api', agent: 'claude', startedAt: at(10, 0) }) }
    ]);
    expect([...tell.keys()].sort()).toEqual(['a', 'b']);
  });
});

describe('middleTruncate', () => {
  it('keeps both ends, the tail longer, within the budget', () => {
    expect(middleTruncate('short', 26)).toBe('short');
    const out = middleTruncate('acme-platform-services-frontend-v2', 20);
    expect([...out]).toHaveLength(20);
    expect(out).toBe('acme-pl…-frontend-v2');
  });
});

describe('cardAccessibleName', () => {
  it('reads name, project, agent, state — then the disambiguator when there is one', () => {
    const id = cardIdentity(facts({ project: 'web', agent: 'claude' }));
    expect(cardAccessibleName(id, 'Needs input')).toBe('Claude Code · web, web, Claude Code, Needs input');
    const onBranch = cardIdentity(facts({ project: 'web', branch: 'main', agent: 'agy' }));
    expect(cardAccessibleName(onBranch, 'Working', 'pane %2')).toBe('Antigravity · web, web on main, Antigravity, Working, pane %2');
    // Nothing names a bare folder's shell: its place is its headline, said once.
    expect(cardAccessibleName(cardIdentity(facts({ folder: '~/notes' })), 'Idle')).toBe('~/notes, Shell, Idle');
  });
});

describe('hostWorthShowing — a card names its host only when that tells the user something', () => {
  it('names no host when every card is on one host, or on the host the user is on', () => {
    expect(hostWorthShowing(['beagle@buildhost2:22', 'beagle@buildhost2:22'])('beagle@buildhost2:22')).toBe(false);
    expect(hostWorthShowing(['local', 'local'])('local')).toBe(false);
    const mixed = hostWorthShowing(['local', 'beagle@buildhost2:22']);
    expect(mixed('local')).toBe(false);
    expect(mixed('beagle@buildhost2:22')).toBe(true);
  });

  it('a card with no host to say carries no chip; one that has one carries it alone, never on the second line', () => {
    const quiet = cardIdentity(facts({ project: 'web', agent: 'claude', host: null, desktop: 'Work' }));
    expect(quiet.host).toBeNull();
    expect(quiet.secondary).toEqual(['Work']);
    // A desktop named after the machine is a host name in disguise: never printed beside the chip.
    const remote = cardIdentity(facts({ project: 'web', agent: 'claude', host: 'buildhost2', hostName: 'devbox-7f3a', desktop: 'devbox-7f3a' }));
    expect(remote.host).toBe('buildhost2');
    expect(remote.secondary).toEqual([]);
  });
});
