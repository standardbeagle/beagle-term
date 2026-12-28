import { describe, it, expect } from 'vitest';
import type { TerminalActivity } from './inbox-model';
import { buildTerminalGroups, cardState, groupAt, IDLE_PROJECT_WINDOW_MS, knownTime, parseProjects, toCard, type HostGroup, type HostProject, type ProjectGroup } from './terminals-model';
import { ACTIVITY_STATE_LABEL } from '$lib/utils/activity-state';
import { resolveFormats, useFormats } from '$lib/utils/formats.svelte';

const NOW = Date.parse('2026-12-07T12:00:00Z');

function act(over: Partial<TerminalActivity> = {}): TerminalActivity {
  return {
    processId: 'p-1',
    sessionManagerId: 'sm-1',
    hostKey: 'local',
    via: null,
    state: 'idle',
    background: false,
    evidence: null,
    title: null,
    agent: null,
    lastOutputAt: null,
    outcome: null,
    since: NOW - 30_000,
    project: null,
    ...over
  };
}

const proj = (over: Partial<HostProject> = {}): HostProject => ({
  key: 'repo:/w/demo', name: 'demo', hostKey: 'local', via: null, lastActive: NOW - 1000, pinned: false, offered: true, ...over
});
const demo = { key: 'repo:/w/demo', name: 'demo' };

describe('services', () => {
  it('are no cards until one waits for the user', () => {
    const cards = (over: Partial<TerminalActivity>) => buildTerminalGroups({ activity: [act({ service: true, ...over })], projects: [], now: NOW })
      .flatMap((h) => h.projects.flatMap((p) => p.cards));
    expect(cards({ state: 'working' })).toEqual([]);
    expect(cards({ state: 'unknown' as TerminalActivity['state'] })).toEqual([]);
    expect(cards({ state: 'needs-input' })).toHaveLength(1);
  });
});

describe('terminal cards speak the shared activity vocabulary', () => {
  it('maps the daemon’s states onto needs-input / stalled / working / ready / disconnected', () => {
    expect(cardState(act({ state: 'needs-input' }), NOW)).toBe('needs-input');
    expect(cardState(act({ state: 'idle', outcome: { at: NOW, said: 'Commit it?', kind: 'asked' } }), NOW)).toBe('needs-input');
    expect(cardState(act({ state: 'working', lastOutputAt: NOW - 1000 }), NOW)).toBe('working');
    // Stalled is the daemon's word (quiet), never a timer over lastOutputAt: that is as of the last frame.
    expect(cardState(act({ state: 'working', lastOutputAt: NOW - 60 * 60_000 }), NOW)).toBe('working');
    expect(cardState(act({ state: 'working', quiet: { since: NOW - 60_000 } }), NOW)).toBe('stalled');
    expect(cardState(act({ state: 'working', background: true, quiet: { since: NOW - 60_000 } }), NOW)).toBe('working');
    expect(cardState(act({ state: 'idle' }), NOW)).toBe('ready');
    expect(cardState(act({ state: 'unknown' as TerminalActivity['state'] }), NOW)).toBe('ready');
    expect(cardState(act({ state: 'needs-input' }), NOW, false)).toBe('disconnected');
  });

  it('labels with the shared words; an idle agent waits for its prompt, an idle shell is idle', () => {
    expect(toCard(act({ state: 'needs-input' }), NOW).label).toBe(ACTIVITY_STATE_LABEL['needs-input']);
    expect(toCard(act({ agent: 'claude' }), NOW).label).toBe('Waiting for its next prompt');
    expect(toCard(act(), NOW).label).toBe('Idle');
    // An agent the daemon has no state for is not idle: the daemon's own word, as on the desktop.
    const why = { level: 'unknown', headline: 'No status', detail: null, rank: 5, since: null } as unknown as TerminalActivity['why'];
    expect(toCard(act({ agent: 'claude', state: 'unknown', why }), NOW)).toMatchObject({ label: 'No status', noStatus: true });
    expect(toCard(act({ agent: 'claude', state: 'unknown' }), NOW)).toMatchObject({ label: 'No status', noStatus: true });
    expect(toCard(act({ state: 'unknown' }), NOW)).toMatchObject({ label: 'Idle', noStatus: false });
    expect(toCard(act({ agent: 'claude', outcome: { at: NOW - 5000, said: 'Done.', kind: 'finished' } }), NOW)).toMatchObject({
      label: 'Finished its turn', line: 'Done.', since: NOW - 5000
    });
  });
});

describe('the time a daemon gave', () => {
  const lastOutputAt = NOW - 60_000;
  it('is the outcome\u2019s, the turn\u2019s start or the last output, never when the page first saw the state', () => {
    expect(knownTime(act({ lastOutputAt }))).toEqual({ said: 'Last output', at: lastOutputAt });
    // An idle agent repaints without a frame, so its last output here may be long past.
    expect(knownTime(act({ agent: 'claude', lastOutputAt }))).toBeNull();
    expect(knownTime(act({ lastOutputAt, outcome: { at: NOW - 9000, said: null, kind: 'finished' } }))).toEqual({ said: 'Finished', at: NOW - 9000 });
    expect(knownTime(act({ outcome: { at: NOW - 9000, said: 'Go?', kind: 'asked' } }))!.said).toBe('Asked');
    expect(knownTime(act({ state: 'working', lastOutputAt, turnStartedAt: NOW - 5000 }))).toEqual({ said: 'Working since', at: NOW - 5000 });
    expect(knownTime(act({ state: 'working', lastOutputAt }))).toBeNull();
    expect(knownTime(act())).toBeNull();
  });

  it('says since when a terminal stands as it does, when its daemon knows', () => {
    const stateSince = NOW - 3 * 3600_000;
    const at = (over: Partial<TerminalActivity>) => knownTime(act({ stateSince, ...over }));
    expect(at({ agent: 'claude' })).toEqual({ said: 'Idle since', at: stateSince });
    expect(at({ lastOutputAt: NOW - 60_000 })).toEqual({ said: 'Idle since', at: stateSince });
    expect(at({ state: 'needs-input' })).toEqual({ said: 'Waiting since', at: stateSince });
    expect(at({ state: 'working' })).toEqual({ said: 'Working since', at: stateSince });
    expect(at({ state: 'unknown', agent: 'claude' })).toEqual({ said: 'No status since', at: stateSince });
    // Nothing reads a plain shell's state, so "unknown since" is when it started, whatever it ran since.
    expect(at({ state: 'unknown', lastOutputAt: NOW - 60_000 })).toEqual({ said: 'Last output', at: NOW - 60_000 });
    expect(at({ state: 'unknown' })).toBeNull();
    // Drawn idle because the user put its question away; it has been waiting all the same.
    expect(at({ agent: 'claude', waitPutAway: true })).toEqual({ said: 'Waiting since', at: stateSince });
    // What says more than the state stays first: the turn that runs, and how the last one ended.
    expect(at({ state: 'working', turnStartedAt: NOW - 5000 })!.at).toBe(NOW - 5000);
    expect(at({ outcome: { at: NOW - 9000, said: null, kind: 'finished' } })).toEqual({ said: 'Finished', at: NOW - 9000 });
  });
});

describe('every terminal, grouped by host and project', () => {
  it('lists every terminal — idle shells included — waiting ones first, and projects with nothing running', () => {
    const groups = buildTerminalGroups({
      now: NOW,
      activity: [
        act({ processId: 'p-shell', project: demo }),
        act({ processId: 'p-ask', state: 'needs-input', agent: 'claude', project: demo }),
        act({ processId: 'p-loose', state: 'working', lastOutputAt: NOW }),
        act({ processId: 'p-remote', hostKey: 'buildhost3', via: 'sm-r', state: 'idle' })
      ],
      projects: [proj(), proj({ key: 'repo:/w/web', name: 'web' }), proj({ key: 'repo:/w/old', name: 'old', lastActive: NOW - IDLE_PROJECT_WINDOW_MS - 1 }),
        proj({ key: 'repo:/w/pin', name: 'pinned', lastActive: 0, pinned: true }), proj({ key: 'repo:/w/scratch', name: 'scratch', offered: false })]
    });
    expect(groups.map((h) => h.hostKey)).toEqual(['local', 'buildhost3']);
    const local = groups[0].projects;
    expect(local.map((g) => g.name)).toEqual(['demo', 'Other terminals', 'pinned', 'web']);
    expect(local[0].cards.map((c) => c.processId)).toEqual(['p-ask', 'p-shell']);
    expect(local[0].waiting).toBe(1);
    expect(local[2].cards).toEqual([]);
    expect(groups[1].projects[0].cards[0].processId).toBe('p-remote');
  });

  it('a host the page cannot reach shows its terminals as disconnected', () => {
    const [h] = buildTerminalGroups({ now: NOW, activity: [act({ hostKey: 'buildhost3', via: 'sm-r' })], projects: [], unreachable: new Set(['buildhost3']) });
    expect(h.reachable).toBe(false);
    expect(h.projects[0].cards[0].state).toBe('disconnected');
  });

  it('reads project:list, skipping rows without a key', () => {
    const list = parseProjects({ projects: [{ key: 'repo:/a', name: 'a', lastActive: new Date(NOW).toISOString(), pinned: true }, { key: 'repo:/t', name: 't', offered: false }, { name: 'x' }] }, 'local', null);
    expect(list).toEqual([{ key: 'repo:/a', name: 'a', hostKey: 'local', via: null, lastActive: NOW, pinned: true, offered: true },
      { key: 'repo:/t', name: 't', hostKey: 'local', via: null, lastActive: 0, pinned: false, offered: false }]);
  });

  it('orders project names as the reader\u2019s language does', () => {
    const named = ['zebra', 'ärende', 'alfa'].map((name) => proj({ key: `repo:/w/${name}`, name }));
    const names = (locale: string) => {
      useFormats({ ...resolveFormats(), locale });
      return buildTerminalGroups({ now: NOW, activity: [], projects: named }).flatMap((h) => h.projects.map((g) => g.name));
    };
    try {
      expect(names('sv-SE')).toEqual(['alfa', 'zebra', 'ärende']);
      expect(names('de-DE')).toEqual(['alfa', 'ärende', 'zebra']);
    } finally {
      useFormats(resolveFormats());
    }
  });
});

describe('one project on one host', () => {
  it('is the group in the lists, else one with nothing running', () => {
    const group: ProjectGroup = { id: 'local|repo:/w/web', key: 'repo:/w/web', name: 'web', hostKey: 'local', via: null, cards: [], waiting: 1 };
    const hosts: HostGroup[] = [{ hostKey: 'local', via: null, reachable: true, projects: [group] }];
    expect(groupAt(hosts, { hostKey: 'local', key: 'repo:/w/web', name: 'web' }, null)).toBe(group);
    expect(groupAt(hosts, { hostKey: 'dev@cellar:22', key: 'repo:/w/web', name: 'web' }, 'host:dev@cellar:22'))
      .toEqual({ id: 'dev@cellar:22|repo:/w/web', key: 'repo:/w/web', name: 'web', hostKey: 'dev@cellar:22', via: 'host:dev@cellar:22', cards: [], waiting: 0 });
  });
});
