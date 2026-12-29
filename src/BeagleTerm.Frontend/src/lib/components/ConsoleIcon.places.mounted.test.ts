// @vitest-environment happy-dom
/**
 * The desktop's console has an icon of its own wherever it is listed or headed, and no other program has it. Its state
 * is a badge on that icon, and it is said as "Console" with the machine its next command runs on.
 */
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(), on: vi.fn(() => () => {}), discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {}), getConnectionStatus: vi.fn(() => 'connected')
}));

const h = vi.hoisted(() => ({ nodes: [] as unknown[] }));
vi.mock('$lib/stores/rail.svelte', async (original) => ({
  ...(await original<object>()), railGraph: () => ({ nodesOf: () => h.nodes })
}));

import { mount, unmount, tick } from 'svelte';
import NodeRow from './rail/NodeRow.svelte';
import DockIcon from './DockIcon.svelte';
import DockCard from './DockCard.svelte';
import DockHoverCard from './DockHoverCard.svelte';
import TileHeader from './TileHeader.svelte';
import GotoOverlay from './GotoOverlay.svelte';
import ProcessPicker from './ProcessPicker.svelte';
import CardHeader from '../../mobile/components/CardHeader.svelte';
import { consoleStore } from '$lib/stores/console.svelte';
import { paneHeaderFacts } from '$lib/stores/pane-header';
import { processIdentity, processLineOf } from '$lib/stores/process-identity';
import { cardAccessibleName, cardIdentity } from '$lib/utils/card-identity';
import { cardFactsOf } from '../../mobile/card-facts';
import { paneTileState } from '$lib/utils/tile-header';
import type { DesktopProcess } from '$lib/types/desktop';

const MACHINE = 'buildhost1';
const HOST_KEY = `ssh://dev@${MACHINE}`;

const make = (over: Partial<DesktopProcess>): DesktopProcess => ({
  id: 'p1', name: 'pwsh', type: 'powershell', command: 'pwsh', state: 'running', sessionManagerId: 'sm1',
  startedAt: new Date(0).toISOString(), ...over
} as DesktopProcess);
const cli = (over: Partial<DesktopProcess> = {}) => make({ cliRole: 'cli', ...over });

/** Everything that is not the console, however like it. A machine shell is never a row; were it one, it has no role here. */
const others: Array<[string, DesktopProcess]> = [
  ['an extra shell', make({ cliRole: 'extra-shell' })],
  ['a machine shell', make({ name: MACHINE })],
  ['a terminal', make({ type: 'pty', name: 'bash', command: 'bash', daemonProcessId: 'd1' })],
  ['an agent terminal', make({ type: 'pty', name: 'claude', command: 'claude', daemonProcessId: 'd1' })]
];

let host: HTMLElement;
let mounted: Array<Record<string, unknown>> = [];
function show(component: unknown, props: Record<string, unknown>) {
  mounted.push(mount(component as never, { target: host, props } as never) as Record<string, unknown>);
}
async function settle() {
  for (let i = 0; i < 4; i++) { await tick(); await Promise.resolve(); }
}
const icon = () => document.querySelector<HTMLElement>('[data-testid="console-icon"]');
const badge = () => icon()!.dataset.badge ?? null;

const desktopOf = (...processes: DesktopProcess[]) => ({ id: 'd1', name: 'Desk', processes, foregroundProcessId: null }) as never;
const nodeOf = (p: DesktopProcess) => ({
  kind: 'process', key: `process:${p.id}`, desktopId: 'd1', hostKey: 'local', hostLabel: null, 
  ...(p.cliRole === 'cli' ? { title: 'Console', console: true } : { title: p.name, detail: p.command }),
  status: 'quiet', facts: {}, project: { repoPath: null }, activate: { to: 'process', desktopId: 'd1', processId: p.id },
  processId: p.id, tile: true, activityId: p.daemonProcessId ?? p.id
});
const phoneIdentity = (p: DesktopProcess) => cardIdentity(cardFactsOf(
  { processId: p.id, hostKey: 'local', agent: null } as never,
  { name: p.name, desktop: 'Desk', ...(p.cliRole === 'cli' ? { console: { target: HOST_KEY } } : {}) }, null));

/** Each place that lists or heads a program, drawn for one process. */
const places: Array<[string, (p: DesktopProcess) => void]> = [
  ['the rail row', (p) => show(NodeRow, { node: nodeOf(p), now: 0, tabStop: true, posinset: 1, setsize: 1, onActivate: () => {}, processId: p.id, processType: p.type, process: p, desktopName: 'Desk' })],
  ['the two-line rail row', (p) => show(NodeRow, { node: nodeOf(p), now: 0, tabStop: true, posinset: 1, setsize: 1, onActivate: () => {}, processId: p.id, processType: p.type, process: p, desktopName: 'Desk', line: processLineOf(p) })],
  ['the dock\'s icon', (p) => show(DockIcon, { process: p, isForeground: false, executing: false, onUndock: () => {}, menuItems: () => [] })],
  ['the dock card', (p) => show(DockCard, { process: p, isForeground: false, executing: false, onUndock: () => {}, collapsed: true })],
  ['the hover card', (p) => show(DockHoverCard, { id: 'h', identity: processIdentity(p), activity: 'ready', rows: [], anchor: { top: 0, left: 0, right: 0, bottom: 0 } })],
  ['the panel header', (p) => { const f = paneHeaderFacts({ process: p, state: 'ready', homeHost: null }); show(TileHeader, { title: f.title, headerState: f.state, console: f.console }); }],
  ['the Go to list', (p) => { h.nodes = [nodeOf(p)]; show(GotoOverlay, { desktops: [desktopOf(p)], activeDesktopId: 'd1', onGoto: () => {}, onClose: () => {} }); }],
  ['the window picker', (p) => show(ProcessPicker, { desktop: desktopOf(p), onSelect: () => {}, onKill: () => {}, onClose: () => {} })],
  ['the phone\'s card', (p) => show(CardHeader, { identity: phoneIdentity(p), hideHost: true })]
];

beforeEach(() => {
  host = document.createElement('div');
  document.body.appendChild(host);
  consoleStore.applyRow('p1', { hosts: [{ hostKey: HOST_KEY, number: 2, processId: 'm1', closed: false }], target: HOST_KEY, shell: null } as never);
});
afterEach(async () => {
  vi.restoreAllMocks();
  for (const m of mounted) await unmount(m);
  mounted = [];
  host.remove();
});

describe.each(places)('%s', (_name, draw) => {
  it('shows the console\'s icon, its name and its machine', async () => {
    draw(cli());
    await settle();
    expect(icon()).not.toBeNull();
    // Drawn, or said where there is room for the icon alone (the dock's icon).
    const said = document.body.textContent + [...document.querySelectorAll('[aria-label]')].map((e) => e.getAttribute('aria-label')).join(' ');
    expect(said).toContain('Console');
    expect(said).toContain(MACHINE);
    expect(said).not.toContain('pwsh');
  });

  it.each(others)('never for %s', async (_kind, p) => {
    draw(p);
    await settle();
    expect(document.body.textContent!.trim()).not.toBe('');
    expect(icon()).toBeNull();
  });
});

describe('a state keeps the icon', () => {
  it('on the panel header and the phone, as the badge', async () => {
    const f = paneHeaderFacts({ process: cli(), homeHost: null });
    const states = [['needs-input', 'needs'], ['working', 'working'], ['disconnected', 'off'], ['ready', null]] as const;
    for (const [state, want] of states) {
      for (const draw of [
        () => show(TileHeader, { title: f.title, headerState: paneTileState(state, 'shell'), console: { link: 'ready' } }),
        () => show(CardHeader, { identity: phoneIdentity(cli()), consoleState: paneTileState(state, 'shell').orb })
      ]) {
        draw();
        await settle();
        expect([state, badge()]).toEqual([state, want]);
        await unmount(mounted.pop()!);
      }
    }
  });

  it.each(places.filter(([n]) => !/hover|phone/.test(n)).flatMap(([n, draw]) => [
    [n, 'connecting', 'pending', draw] as const, [n, 'failed', 'off', draw] as const
  ]))('%s: a machine that is %s is a badge, not another icon', async (_name, link, mark, draw) => {
    vi.spyOn(consoleStore, 'statusOf').mockReturnValue(link);
    draw(cli());
    await settle();
    expect(badge()).toBe(mark);
    // One state at most: the icon's own.
    expect(icon()!.querySelectorAll('svg.orb')).toHaveLength(1);
  });

  it('working is drawn still', async () => {
    show(TileHeader, { title: paneHeaderFacts({ process: cli(), homeHost: null }).title, headerState: paneTileState('working', 'shell'), console: { link: 'ready' } });
    await settle();
    expect(icon()!.querySelector('.flow')).toBeNull();
  });
});

describe('what a screen reader says', () => {
  it('names the console and its machine', async () => {
    for (const name of ['the rail row', 'the dock\'s icon', 'the dock card', 'the window picker']) {
      places.find(([n]) => n === name)![1](cli());
      await settle();
      const said = [...document.querySelectorAll('[aria-label]')].map((e) => e.getAttribute('aria-label')).join('|') + (name === 'the window picker' ? host.textContent : '');
      expect([name, said.includes('Console'), said.includes(MACHINE)]).toEqual([name, true, true]);
      await unmount(mounted.pop()!);
    }
    expect(paneHeaderFacts({ process: cli(), homeHost: null }).label).toMatch(new RegExp(`Console.*${MACHINE}`));
    expect(cardAccessibleName(phoneIdentity(cli()), 'idle', null)).toMatch(new RegExp(`Console.*${MACHINE}`));
  });
});

it('the window picker lists the console first', async () => {
  show(ProcessPicker, { desktop: desktopOf(make({ id: 'x', type: 'pty', name: 'htop', command: 'htop' }), cli()), onSelect: () => {}, onKill: () => {}, onClose: () => {} });
  await settle();
  expect(host.textContent!.indexOf('Console')).toBeLessThan(host.textContent!.indexOf('htop'));
});
