// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});

const rpcCalls = vi.hoisted(() => [] as { method: string; payload: unknown }[]);
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: (method: string, payload: unknown) => {
    rpcCalls.push({ method, payload });
    return Promise.resolve({ ok: true, value: { started: true } });
  },
  request: () => Promise.resolve({})
}));

import { flushSync, mount, unmount, tick } from 'svelte';
import { SvelteMap } from 'svelte/reactivity';
import DesktopRow from './DesktopRow.svelte';
import { liveUpgradeStore } from '$lib/stores/live-upgrade.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

async function rowFor(props: Record<string, unknown>): Promise<HTMLElement> {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(DesktopRow, {
    target: host,
    // Defined, not spread: a prop given as a getter stays one, as a parent's markup hands it.
    props: Object.defineProperties({
      desktop: { id: 'd1', name: 'Desktop 1', processes: [{ id: 'p1' }] },
      isActive: false,
      canClose: true,
      collapsed: false,
      executing: false,
      onActivate: () => {},
      onClose: () => {},
      onRename: () => {}
    }, Object.getOwnPropertyDescriptors(props))
  } as never) as Record<string, unknown>;
  await tick();
  return host.querySelector<HTMLElement>('.tab')!;
}

/** What the tile's corner draws: the orb's shape, or null when quiet. */
const orb = (row: HTMLElement) => row.querySelector('.state-indicator .orb')?.getAttribute('data-s') ?? null;
const agg = (over: Record<string, number>) => ({ total: 0, needs: 0, working: 0, quiet: 0, running: 0, failed: 0, lost: 0, disconnected: 0, unverified: 0, ...over });
const classes = (row: HTMLElement) => [...row.querySelector('.state-indicator')!.classList];

describe('a desktop row carries one badge on its monogram (spec §2.4, §7.5)', () => {
  it('rests with no badge, and the indicator still present and idle', async () => {
    const row = await rowFor({});
    expect(orb(row)).toBeNull();
    expect(classes(row)).toContain('state-idle');
  });

  it('shows work in flight, and the indicator says executing', async () => {
    const row = await rowFor({ executing: true });
    expect(orb(row)).toBe('working');
    expect(classes(row)).toContain('state-executing');
  });

  it('shows a dropped host over work in flight', async () => {
    expect(orb(await rowFor({ connectionIndicator: 'failed', executing: true }))).toBe('off');
  });

  it('puts a question above everything, a dropped host included', async () => {
    const row = await rowFor({ needsInput: true, connectionIndicator: 'disconnected' });
    expect(orb(row)).toBe('needs');
    expect(row.classList).toContain('needs-input');
  });

  it('a failed last command outranks a dropped host', async () => {
    const row = await rowFor({ hasError: true, connectionIndicator: 'failed' });
    expect(orb(row)).toBe('fail');
    expect(classes(row)).toContain('state-error');
  });

  it('works on a collapsed rail too, with no name and the tile kept', async () => {
    const row = await rowFor({ collapsed: true, needsInput: true });
    expect(orb(row)).toBe('needs');
    expect(row.querySelector('.tab-name')).toBeNull();
    expect(row.querySelector('.card-initials')?.getAttribute('data-initials')).toBe('D1');
  });

  it('in a narrow list keeps its whole name, and the hover says what is under it', async () => {
    const badges = [{ key: 'mode', value: 'split', processId: 'd2' }];
    for (const room of ['name', 'tall']) {
      const row = await rowFor({ room, badges, host: { label: 'devbox', title: 'ssh devbox', state: 'connected' } });
      const name = row.querySelector<HTMLElement>('.tab-name')!;
      expect(name.textContent).toBe('Desktop 1');
      expect(name.closest<HTMLElement>('.lead')!.title).toBe('Desktop 1 — idle · ssh devbox · mode=split');
      expect(row.querySelector('[data-testid="activity-badges"]')).toBeNull();
      expect(row.getAttribute('aria-label')).toContain('mode=split');
    }
    expect((await rowFor({})).querySelector<HTMLElement>('.lead')!.hasAttribute('title')).toBe(false);
  });

  it('in a narrow list says the project first and whole, its own name after it, and every project in the hover', async () => {
    const project = { text: 'standardbeagle-tools +1', title: 'standardbeagle-tools, agnt', kind: 'project', name: 'standardbeagle-tools', more: 1 };
    const row = await rowFor({ room: 'tall', project });
    expect(row.classList).toContain('two-names');
    expect(row.querySelector('[data-testid="desktop-project"]')!.textContent).toBe('standardbeagle-tools +1');
    expect(row.querySelector('.tab-name')!.textContent).toBe('Desktop 1');
    expect(row.querySelector<HTMLElement>('.lead')!.title).toBe('standardbeagle-tools, agnt · Desktop 1 — idle');
    // The row's height comes from its names, never from what the state says.
    expect((await rowFor({ room: 'tall' })).classList).not.toContain('two-names');
    expect((await rowFor({ room: 'tall', project, ownLines: 2 })).classList).toContain('own-two');
  });

  it('at the largest text says "needs you" on the line of its own name\'s second part, and keeps its height', async () => {
    const project = { text: 'standardbeagle-tools', title: 'standardbeagle-tools', kind: 'project', name: 'standardbeagle-tools', more: 0 };
    const ownName = (row: HTMLElement) => row.querySelector('.tab-name .rn')!.classList;
    const [quiet, waits] = [agg({ total: 2, quiet: 2 }), agg({ total: 2, disconnected: 1, needs: 1 })];
    for (const [aggregate, expanded, wraps] of [[quiet, false, true], [waits, false, false], [waits, true, true]] as const) {
      const row = await rowFor({ room: 'tall', project, ownLines: 2, aggregate, expanded });
      expect(ownName(row).contains('wrap'), `needs ${aggregate.needs}, expanded ${expanded}`).toBe(wraps);
      expect(row.classList).toContain('own-two');
      // The words come before the count, which the hover has.
      if (aggregate.needs) {
        // The line has room for one: it comes before a lost connection, as on the badge.
        expect([...row.querySelectorAll('.sg')].map((e) => e.textContent)[0]).toBe('needs you');
        expect(row.querySelector('.lead')!.getAttribute('title')).toContain('1 needs you');
      }
      unmount(mounted!);
      mounted = null;
      host?.remove();
    }
  });

  it('in a narrow list cuts a name that says the project after it, and still counts the others', async () => {
    const named = (name: string) => ({ id: 'd1', name, processes: [{ id: 'p1' }] });
    const project = { text: 'standardbeagle-tools +2', title: 'standardbeagle-tools, agnt, track', kind: 'project', name: 'standardbeagle-tools', more: 2 };
    const row = await rowFor({ room: 'tall', project, desktop: named('standardbeagle-tools releases') });
    expect(row.querySelector('[data-testid="desktop-project"]')!.textContent).toBe('standardbeagle-tools +2');
    expect(row.querySelector('.tab-name')!.textContent).toBe('releases');
    expect(row.classList).toContain('two-names');
    expect(row.getAttribute('aria-label')).toBe('standardbeagle-tools +2, releases, idle, Enter to open, Delete to close');
    unmount(mounted!);
    mounted = null;
    host?.remove();
    // Named exactly for it: one name, and the count.
    const same = await rowFor({ room: 'tall', project, desktop: named('standardbeagle-tools') });
    expect(same.querySelector('[data-testid="desktop-project"]')).toBeNull();
    expect(same.querySelector('.tab-name')!.textContent).toBe('standardbeagle-tools +2');
    expect(same.classList).not.toContain('two-names');
  });

  it('marks unseen activity on a background desktop, never on the open one', async () => {
    const away = await rowFor({ unreadCount: 3 });
    expect(orb(away)).toBe('unseen');
    expect(away.querySelector('.unread-badge')).not.toBeNull();
    expect(away.getAttribute('aria-label')).toContain('3 unread');
    unmount(mounted!);
    mounted = null;
    host?.remove();

    const open = await rowFor({ unreadCount: 3, isActive: true });
    expect(orb(open)).toBeNull();
    expect(open.querySelector('.unread-badge')).toBeNull();
  });
});

describe('a desktop row names what it shows (WCAG 2.5.3, axe label-content-name-mismatch)', () => {
  it('draws the monogram\'s initials with CSS, so they are not text the name leaves out', async () => {
    const row = await rowFor({});
    const tile = row.querySelector('.card-initials')!;
    expect(tile.getAttribute('data-initials')).toBe('D1');
    expect(tile.textContent?.trim()).toBe('');
  });

  it('carries the meta line\'s branch and path, in the order shown', async () => {
    const row = await rowFor({ gitBranch: 'main', cwd: '~/work/app' });
    // The state first, always (core-state UI Decision 7): an idle desktop says so.
    expect(row.getAttribute('aria-label')).toBe('Desktop 1, idle, main, ~/work/app, Enter to open, Delete to close');
  });
});

describe('a desktop row says where it runs', () => {
  it('a local desktop has no host tag', async () => {
    expect((await rowFor({})).querySelector('.connection-badge')).toBeNull();
  });

  it('a remote desktop shows its host, never an empty tag', async () => {
    const row = await rowFor({ host: { label: 'devbox', title: 'ssh devbox', state: 'connected' } });
    const tag = row.querySelector('.connection-badge')!;
    expect(tag.textContent?.trim()).toBe('devbox');
    expect(tag.getAttribute('data-c')).toBe('ok');
    // Decision 3/7: the state first, the machine once at the end of the meta line.
    expect(row.getAttribute('aria-label')).toBe('Desktop 1, idle, devbox, Enter to open, Delete to close');
    const meta = [...row.querySelectorAll('.m .sg')].map((e) => e.textContent?.trim());
    expect(meta).toEqual(['idle', 'devbox']);
  });

  it('a desktop at home on this computer names it in plain text at the end, never as a connection badge', async () => {
    const row = await rowFor({ home: { label: 'buildhost2', title: 'buildhost2 · this computer' }, gitBranch: 'main' });
    expect(row.querySelector('.connection-badge')).toBeNull();
    expect(row.querySelector('[data-testid="desktop-home-host"]')?.textContent).toBe('buildhost2');
    // The machine stays ahead of the phrases a full line drops first (a branch, a path).
    expect(row.getAttribute('aria-label')).toBe('Desktop 1, idle, buildhost2, main, Enter to open, Delete to close');
  });

  it('counts quiet terminals apart from working ones', async () => {
    const row = await rowFor({ aggregate: agg({ total: 3, working: 1, quiet: 2 }) });
    expect(row.getAttribute('aria-label')).toBe('Desktop 1, 2 quiet, 1 working, Enter to open, Delete to close');
  });

  it('a reconnecting host is dashed, a lost one is down', async () => {
    expect((await rowFor({ host: { label: 'h', title: 'ssh h', state: 'reconnecting' } }))
      .querySelector('.connection-badge')?.getAttribute('data-c')).toBe('re');
    unmount(mounted!);
    mounted = null;
    host?.remove();
    expect((await rowFor({ host: { label: 'h', title: 'ssh h', state: 'failed' } }))
      .querySelector('.connection-badge')?.getAttribute('data-c')).toBe('down');
  });

  it('a phrase after the host tag carries a separator; the first phrase never does', async () => {
    const row = await rowFor({ gitBranch: 'main', cwd: '~/src' });
    const phrases = [...row.querySelectorAll('.m .sg')];
    expect(phrases.map((p) => p.textContent)).toEqual(['idle', 'main', '~/src']);
    expect(phrases[0].classList).not.toContain('d');
    expect(phrases[1].classList).toContain('d');
  });
});

// The user's rule: "The summary text should never bury the project name". It is the row's first and strongest text; the
// desktop's own name comes after it, the counts and the host on the line below.
describe('a desktop row leads with the project its terminals work in', () => {
  const desktop = { id: 'd1', name: 'buildhost2', processes: [{ id: 'p1' }, { id: 'p2' }, { id: 'p3' }] };
  const line = (row: HTMLElement) => [...row.querySelectorAll('.m .sg')].map((p) => p.textContent?.trim());
  const title = (row: HTMLElement) => [...row.querySelectorAll('.l1 .p, .l1 .t, .l1 .more')].map((p) => p.textContent?.trim());

  it('puts the project first, then the name; the counts and the host are the line below', async () => {
    const row = await rowFor({
      desktop,
      project: { text: 'agnt +1', title: 'agnt, beagle-term', kind: 'project', name: 'agnt', more: 1 },
      aggregate: agg({ total: 3, working: 3 }),
      host: { label: 'devbox', title: 'ssh devbox', state: 'connected' }
    });
    expect(title(row)).toEqual(['agnt +1', 'buildhost2']);
    expect(line(row)).toEqual(['3 working', 'devbox']);
    expect(row.querySelector('[data-testid="desktop-project"]')!.getAttribute('title')).toBe('agnt, beagle-term');
    expect(row.querySelector('.tab-name')!.classList).toContain('beside');
    expect(row.getAttribute('aria-label')).toBe('agnt +1, buildhost2, 3 working, devbox, Enter to open, Delete to close');
  });

  it('keeps a one-terminal desktop\'s branch, and drops the path the project already names', async () => {
    const row = await rowFor({
      project: { text: 'beagle-term', title: 'beagle-term', kind: 'project', name: 'beagle-term', more: 0 },
      home: { label: 'buildhost2', title: 'buildhost2 · this computer' }, gitBranch: 'main', cwd: '~/work/beagle-term'
    });
    expect(title(row)).toEqual(['beagle-term', 'Desktop 1']);
    expect(line(row)).toEqual(['idle', 'buildhost2', 'main']);
  });

  it('says the project once when the name starts with it, and keeps the count of the others', async () => {
    const row = await rowFor({
      desktop: { ...desktop, name: 'Beagle Term releases' },
      project: { text: 'beagle-term +2', title: 'beagle-term, agnt, track', kind: 'project', name: 'beagle-term', more: 2 }
    });
    expect(title(row)).toEqual(['Beagle Term releases', '+2']);
    expect(row.querySelector('.tab-name')!.classList).not.toContain('beside');
    expect(row.getAttribute('aria-label')).toBe('Beagle Term releases, +2, idle, Enter to open, Delete to close');
  });

  it('a folder is no project: the name leads, the folder is on the line below', async () => {
    const row = await rowFor({ desktop, project: { text: 'scratch', title: 'scratch', kind: 'folder', name: 'scratch', more: 0 } });
    expect(title(row)).toEqual(['buildhost2']);
    expect(line(row)).toEqual(['scratch', 'idle']);
  });

  it('renaming edits the desktop\'s name alone', async () => {
    const row = await rowFor({ desktop, project: { text: 'agnt', title: 'agnt', kind: 'project', name: 'agnt', more: 0 } });
    row.dispatchEvent(new MouseEvent('dblclick', { bubbles: true }));
    await tick();
    expect(row.querySelector<HTMLInputElement>('.tab-rename-input')!.value).toBe('buildhost2');
    expect(title(row)).toEqual([]);
  });

  it('says a lost terminal as lost, in the error tone', async () => {
    const row = await rowFor({ aggregate: agg({ total: 1, lost: 1 }) });
    expect(line(row)).toEqual(['1 lost']);
    expect(row.querySelector('.m .sg')!.classList).toContain('err');
  });

  /**
   * The project goes missing while the row is redrawn: after its `{#if}` let the markup in, before the markup has read
   * all of it. Svelte 5.63 does that when stores call `flushSync` during an update (a docked program that closes). Here
   * the markup's first read of the lead takes it away.
   */
  it.each([
    ['beside the name', 'buildhost2'],
    ['said by the name', 'agnt releases']
  ])('draws on when the project goes missing between two reads of the markup: %s', async (_where, name) => {
    const lead = { text: 'agnt +1', title: 'agnt, beagle-term', kind: 'project', name: 'agnt', more: 1 };
    const leads = new SvelteMap<string, object>([['d1', lead]]);
    const row = await rowFor({ desktop: { ...desktop, name }, get project() { return leads.get('d1'); } });
    let taken = false;
    flushSync(() => leads.set('d1', {
      ...lead, text: 'agnt +2', more: 2,
      get title() {
        // A derived may not write state, so one that reads the title first is let through: only the markup takes it.
        if (!taken) try { leads.delete('d1'); taken = true; } catch { /* read by a derived */ }
        return 'agnt, beagle-term, track';
      }
    }));
    await tick();
    expect(taken).toBe(true);
    expect(title(row)).toEqual([name]);
  });

  it('has no lead when nothing names a project or folder', async () => {
    expect(line(await rowFor({ desktop, aggregate: agg({ total: 3, working: 1 }) }))).toEqual(['1 working']);
  });
});

describe('a desktop row keeps the card contracts (§9.1)', () => {
  it('has no close affordance when it is the last desktop', async () => {
    expect((await rowFor({ canClose: false })).querySelector('.tab-close')).toBeNull();
  });

  it('closes on mousedown of the close mark (Delete is the tree\'s, see DesktopTree.mounted.test.ts)', async () => {
    const onClose = vi.fn();
    const row = await rowFor({ onClose });
    row.querySelector('.tab-close')!.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    expect(onClose).toHaveBeenCalledTimes(1);
  });
});

describe('a desktop row is a tree item (spec §5.3)', () => {
  it('is level 1, selected when it is the open desktop, and holds the tab stop only when told', async () => {
    const row = await rowFor({ isActive: true, tabStop: true });
    expect(row.getAttribute('role')).toBe('treeitem');
    expect(row.getAttribute('aria-level')).toBe('1');
    expect(row.getAttribute('aria-selected')).toBe('true');
    expect(row.getAttribute('tabindex')).toBe('0');
    expect(row.hasAttribute('aria-expanded')).toBe(false);
  });

  it('says expanded or collapsed only when it has children, and owns its group while expanded', async () => {
    const closed = await rowFor({ aggregate: agg({ total: 2 }), groupId: 'g1' });
    expect(closed.getAttribute('aria-expanded')).toBe('false');
    expect(closed.hasAttribute('aria-owns')).toBe(false);
    expect(closed.getAttribute('tabindex')).toBe('-1');
    unmount(mounted!);
    mounted = null;
    host?.remove();
    const open = await rowFor({ aggregate: agg({ total: 2 }), groupId: 'g1', expanded: true });
    expect(open.getAttribute('aria-expanded')).toBe('true');
    expect(open.getAttribute('aria-owns')).toBe('g1');
  });

  it('names its children\'s counts and what Enter does', async () => {
    const row = await rowFor({ aggregate: agg({ total: 3, needs: 1, working: 2 }), executing: true });
    expect(row.getAttribute('aria-label')).toBe('Desktop 1, 1 needs you, 2 working, Enter to open, Delete to close');
  });

  it('raises the needs badge for a blocked child, but leaves the needs-input class to attention', async () => {
    const row = await rowFor({ aggregate: agg({ total: 1, needs: 1 }) });
    expect(orb(row)).toBe('needs');
    expect(row.classList).not.toContain('needs-input');
  });

  it('toggles on mousedown of the chevron without activating', async () => {
    const onToggle = vi.fn();
    const onActivate = vi.fn();
    const row = await rowFor({ aggregate: agg({ total: 1 }), onToggle, onActivate });
    const chev = row.querySelector('.chev')!;
    chev.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    chev.dispatchEvent(new MouseEvent('click', { bubbles: true }));
    expect(onToggle).toHaveBeenCalledTimes(1);
    expect(onActivate).not.toHaveBeenCalled();
  });
});

describe('a desktop of several terminals describes the desktop, not one of them', () => {
  const desktop = { id: 'd1', name: 'build', processes: [{ id: 'p1' }, { id: 'p2' }, { id: 'p3' }] };
  const line = (row: HTMLElement) => [...row.querySelectorAll('.m .sg')].map((p) => p.textContent);

  it('says what its terminals are doing, what needs the user first, and no branch or path', async () => {
    const row = await rowFor({ desktop, gitBranch: 'main', cwd: '~/src', aggregate: agg({ total: 3, needs: 1, working: 2 }) });
    expect(line(row)).toEqual(['1 needs you', '2 working']);
    expect(row.querySelector('.m .sg')!.classList).toContain('needs');
    expect(row.getAttribute('aria-label')).toBe('build, 1 needs you, 2 working, Enter to open, Delete to close');
  });

  it('a quiet one says idle, never nothing', async () => {
    expect(line(await rowFor({ desktop, cwd: '~/src', aggregate: agg({ total: 3 }) }))).toEqual(['idle']);
  });
});

describe('a desktop row shows its one terminal\'s status badges', () => {
  const badges = [{ key: 'proxy', value: ':3000', action: 'open', processId: 'dp-1' }, { key: 'errors', value: '2', processId: 'dp-1' }];

  it('renders them under the name, inert inside the treeitem, named in its label, and raises no attention', async () => {
    const row = await rowFor({ badges });
    const chips = [...row.querySelectorAll<HTMLElement>('[data-testid="activity-badge"]')];
    expect(chips.map((c) => c.textContent)).toEqual(['proxy=:3000', 'errors=2']);
    expect(row.querySelector('[data-testid="activity-badges"] button')).toBeNull();
    expect(row.getAttribute('aria-label')).toContain('proxy=:3000');
    expect(row.classList.contains('needs-input')).toBe(false);
    expect(orb(row)).toBeNull();
  });

  it('shows none when collapsed', async () => {
    const row = await rowFor({ badges, collapsed: true });
    expect(row.querySelector('[data-testid="activity-badges"]')).toBeNull();
  });
});

describe('a host that keeps an early build of the session server says so on its tag', () => {
  const early = { build: 'a1b2c3d4e5f60718', until: Date.now() + 3_600_000 };
  const remote = { label: 'devbox', title: 'ssh devbox', state: 'connected', color: undefined, quiet: true, early };

  it('with the build in the tooltip, on a tag that is otherwise its dot alone', async () => {
    await rowFor({ host: remote });
    const tag = host!.querySelector<HTMLElement>('.connection-badge')!;
    expect(tag.querySelector('[data-testid="host-early-build"]')?.textContent).toBe('early build');
    expect(tag.title).toContain('a1b2c3d4');
    expect(tag.getAttribute('data-quiet')).toBeNull();
  });

  it('gives way to a live upgrade, which ends it', async () => {
    await rowFor({ host: { ...remote, upgrade: { phase: 'upgrading', since: Date.now() } } });
    expect(host!.querySelector('[data-testid="host-early-build"]')).toBeNull();
    expect(host!.querySelector('[data-testid="host-upgrade"]')?.textContent).toBe('upgrading');
  });
});

describe('a host whose session server is upgraded live shows it on its tag, and nowhere else', () => {
  const remote = { label: 'devbox', title: 'ssh devbox', state: 'reconnecting', color: undefined };

  it('says "upgrading" with the version change in the tooltip, not "reconnecting"', async () => {
    await rowFor({ host: { ...remote, upgrade: { phase: 'upgrading', fromVersion: '1.0.0', toVersion: '1.1.0', since: Date.now() } } });
    const tag = host!.querySelector<HTMLElement>('.connection-badge')!;
    expect(tag.getAttribute('data-upgrade')).toBe('upgrading');
    expect(tag.getAttribute('data-c')).toBe('ok');
    expect(tag.querySelector('[data-testid="host-upgrade"]')?.textContent).toBe('upgrading');
    expect(tag.title).toContain('1.0.0 → 1.1.0');
  });

  it('says "upgraded" once done', async () => {
    await rowFor({ host: { ...remote, state: 'connected', upgrade: { phase: 'upgraded', since: Date.now() } } });
    expect(host!.querySelector('[data-testid="host-upgrade"]')?.textContent).toBe('upgraded');
  });

  it('a plain host tag without one', async () => {
    await rowFor({ host: { ...remote, state: 'connected' } });
    expect(host!.querySelector('[data-testid="host-upgrade"]')).toBeNull();
    expect(host!.querySelector('.connection-badge')!.getAttribute('data-upgrade')).toBeNull();
  });

  it('says "upgrade pending" while it waits for agent chats, and Upgrade now tells the waiting upgrade to go', async () => {
    liveUpgradeStore.reset();
    liveUpgradeStore.apply({ connectionKey: 'me@devbox:22', phase: 'pending', detail: 'waiting for 1 chat' });
    const upgrade = liveUpgradeStore.statusOf('me@devbox:22');
    await rowFor({ host: { ...remote, state: 'connected', upgrade } });
    const tag = host!.querySelector<HTMLElement>('.connection-badge')!;
    expect(tag.getAttribute('data-upgrade')).toBe('pending');
    expect(tag.querySelector('[data-testid="host-upgrade"]')?.textContent).toBe('upgrade pending');
    expect(tag.title).toContain('waiting for 1 chat');

    rpcCalls.length = 0;
    tag.querySelector<HTMLElement>('[data-testid="upgrade-now"]')!.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    expect(rpcCalls).toEqual([{ method: 'connection:replaceServer', payload: { connectionKey: 'me@devbox:22', when: 'now' } }]);
    liveUpgradeStore.reset();
  });

  it('offers Upgrade now once in a narrow list, with the buttons', async () => {
    const upgrade = { phase: 'pending', connectionKey: 'me@devbox:22', since: Date.now() };
    for (const props of [{ host: { ...remote, state: 'connected', upgrade } }, { localUpgrade: upgrade }]) {
      const row = await rowFor({ room: 'tall', ...props });
      expect([...row.querySelectorAll('[data-testid="upgrade-now"]')].map((el) => !!el.closest('.acts'))).toEqual([true]);
    }
  });

  it('at the largest text "needs you" comes before this computer\'s own upgrade, and a screen reader hears how many', async () => {
    const localUpgrade = { phase: 'pending', connectionKey: 'local', since: Date.now() };
    const row = await rowFor({ room: 'tall', ownLines: 2, localUpgrade, aggregate: agg({ total: 2, needs: 2 }) });
    expect([...row.querySelectorAll('.sg')].map((e) => e.textContent?.trim())).toEqual(['needs you', 'upgrade pending']);
    expect(row.getAttribute('aria-label')).toContain('2 need you');
  });

  it('offers no Upgrade now on an upgrade that is already running', async () => {
    await rowFor({ host: { ...remote, upgrade: { phase: 'upgrading', since: Date.now() } } });
    expect(host!.querySelector('[data-testid="upgrade-now"]')).toBeNull();
  });

  it("a local desktop shows this computer's own upgrade as a chip", async () => {
    await rowFor({ localUpgrade: { phase: 'upgrading', fromVersion: 'a', toVersion: 'b', since: Date.now() } });
    const chip = host!.querySelector<HTMLElement>('[data-testid="local-upgrade"]')!;
    expect(chip.textContent?.trim()).toBe('upgrading');
    expect(chip.title).toContain('a → b');
  });
});
