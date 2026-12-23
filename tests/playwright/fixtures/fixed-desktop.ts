/**
 * A desktop drawn from fixed data: the window's `/ws` is answered in the test (`page.routeWebSocket`), so a spec
 * needs only the frontend, and what it draws is the same on every run. The shapes are the ones the backend sends:
 * `desktop:restore`, `sm:connect`, `sm:list-processes`, `process:listActivity`, `process:preview`, `project:summary`.
 *
 * `TERMINALS` is a busy desktop as people really have one: several agents on several projects, most of them started
 * by the same command line, some with a session title, two agent chats, a dev server and a shell.
 */
import type { Locator, Page, WebSocketRoute } from '@playwright/test';

export interface FixedTerminal {
  id: string;
  type?: 'pty' | 'agent' | 'powershell';
  /** The layout row's name: for a terminal, the line that started it. */
  name: string;
  command: string;
  args?: string[];
  column?: string;
  /** The daemon's record (`process:listActivity`); absent for a row that is no daemon process. */
  activity?: Record<string, unknown>;
  screen?: string[];
}

const MIN = 60_000;
export const FIXED_SM = 'sm-fixed';
export const DESKTOP_ID = 'desk-1';
const INSTANCE = 'daemon-1';

const project = (name: string, branch = 'main') => ({ key: `origin:github.com/acme/${name}`, name, branch });
const claudeScreen = (doing: string, last: string[]) => [
  '╭──────────────────────────────────────────────────────────────────────────╮',
  `│ ✳ ${doing.padEnd(70)} │`,
  '╰──────────────────────────────────────────────────────────────────────────╯',
  '', ...last, '',
  '────────────────────────────────────────────────────────────────────────────',
  '> ',
  '────────────────────────────────────────────────────────────────────────────',
  '  ⏵⏵ bypass permissions on (shift+tab to cycle)'
];

export function fixedTerminals(now: number): FixedTerminal[] {
  const claude = '--dangerously-skip-permissions';
  return [
    { id: 't-ask', name: `claude ${claude}`, command: 'claude', args: [claude], column: 'main',
      activity: { state: 'needs-input', agent: 'claude', name: 'Ship the billing migration', nameSource: 'title', title: 'Ship the billing migration',
        commandLine: `claude ${claude}`, project: project('ledger', 'feat/billing-v2'), evidence: 'Do you want to run the migration on staging?',
        why: { level: 'needs-you', rank: 0, headline: 'Needs you', detail: 'permission to run a command', ageStyle: 'headline', ageFrom: now - 4 * MIN } },
      screen: claudeScreen('Ship the billing migration', ['● Bash(make migrate ENV=staging)', '  Do you want to run the migration on staging?', '  ❯ 1. Yes', '    2. No, tell Claude what to do differently']) },
    { id: 't-work', name: `claude ${claude} -c`, command: 'claude', args: [claude, '-c'], column: 'main',
      activity: { state: 'working', agent: 'claude', name: 'Fix the flaky login test', nameSource: 'title', title: 'Fix the flaky login test',
        commandLine: `claude ${claude} -c`, project: project('storefront', 'fix/login-flake'), flowing: true, turnStartedAt: now - 12 * MIN,
        why: { level: 'working', rank: 3, headline: 'Working', detail: '2 subagents running', ageStyle: 'active' } },
      screen: claudeScreen('Fix the flaky login test', ['● Read(tests/login.spec.ts)', '● Update(tests/login.spec.ts)', '  ⎿  Added 6 lines, removed 2 lines', '✻ Thinking… (12m 04s · esc to interrupt)']) },
    { id: 't-fleet', name: `claude ${claude}`, command: 'claude', args: [claude], column: 'main',
      activity: { state: 'working', phase: 'background', agent: 'claude', name: 'Summit transparent feature rendering', nameSource: 'title', title: 'Summit transparent feature rendering',
        commandLine: `claude ${claude}`, project: project('mapkit'),
        why: { level: 'waiting', rank: 2, headline: 'Working', detail: 'waiting on 3 queued runs', ageStyle: 'trailing', ageFrom: now - 6 * MIN,
          estimate: { kind: 'starts', at: now + 9 * MIN, basis: 'p90 of 12 runs' } } },
      screen: claudeScreen('Summit transparent feature rendering', ['● Bash(run the render suite)', '  ⎿  Running in the background', '  1 shell still running']) },
    { id: 't-idle', name: `claude ${claude}`, command: 'claude', args: [claude], column: 'main',
      activity: { state: 'idle', agent: 'claude', name: 'Agent rules and memories overview', nameSource: 'title', title: 'Agent rules and memories overview',
        commandLine: `claude ${claude}`, project: project('dev-setup'), outcome: { at: now - 26 * MIN, kind: 'finished', said: 'All 41 rules are in place.' },
        why: { level: 'idle', rank: 4, headline: 'Idle', ageStyle: 'trailing', ageFrom: now - 26 * MIN } },
      screen: claudeScreen('Agent rules and memories overview', ['● All 41 rules are in place.', '  Nothing left to do here.']) },
    { id: 't-agy', name: `agy -c ${claude}`, command: 'agy', args: ['-c', claude], column: 'icons',
      activity: { state: 'working', agent: 'agy', name: 'Image generation setup', nameSource: 'title', title: 'Image generation setup',
        commandLine: `agy -c ${claude}`, project: project('storyteller'), flowing: true,
        why: { level: 'working', rank: 3, headline: 'Working', ageStyle: 'active' } } },
    { id: 't-same', name: `claude ${claude}`, command: 'claude', args: [claude], column: 'icons',
      activity: { state: 'working', agent: 'claude', name: 'Claude Code · storefront', nameSource: 'agent', commandLine: `claude ${claude}`,
        project: project('storefront', 'feat/checkout'), quiet: { since: now - 14 * MIN, why: 'no output' },
        why: { level: 'stuck', rank: 1, headline: 'Quiet', ageStyle: 'headline', ageFrom: now - 14 * MIN, quietAfterMs: 0 } } },
    { id: 't-cdsp', name: 'cdsp', command: 'cdsp', args: [], column: 'icons',
      activity: { state: 'idle', agent: 'claude', name: 'WP hosting: rebuild', nameSource: 'user', commandLine: 'cdsp', title: 'WordPress hosting rebuild',
        project: project('proj-manage'), why: { level: 'idle', rank: 4, headline: 'Idle', ageStyle: 'trailing', ageFrom: now - 62 * MIN } } },
    { id: 't-usage', name: 'ai-usage', command: 'ai-usage', args: ['--open'], column: 'icons',
      activity: { state: 'unknown', name: 'ai-usage --open', nameSource: 'command', commandLine: 'ai-usage --open', project: project('proj-manage'),
        status: 'serving on :4310' } },
    { id: 't-chat1', type: 'agent', name: `1 · agy ${claude}`, command: 'acp', column: 'main' },
    { id: 't-chat2', type: 'agent', name: `1 · agy ${claude}`, command: 'acp', column: 'icons' },
    { id: 't-notitle', name: `claude ${claude} -c`, command: 'claude', args: [claude, '-c'], column: 'icons',
      activity: { state: 'idle', agent: 'claude', name: 'Claude Code · ledger', nameSource: 'agent', commandLine: `claude ${claude} -c`,
        project: project('ledger'), why: { level: 'idle', rank: 4, headline: 'Idle', ageStyle: 'trailing', ageFrom: now - 3 * MIN } } },
    { id: 't-twin', name: `claude ${claude}`, command: 'claude', args: [claude], column: 'icons',
      activity: { state: 'working', agent: 'claude', name: 'Claude Code · ledger', nameSource: 'agent', commandLine: `claude ${claude}`,
        project: project('ledger', 'fix/rounding'), flowing: true, turnStartedAt: now - 2 * MIN, why: { level: 'working', rank: 3, headline: 'Working', ageStyle: 'active' } } }
  ];
}

/** Another open desktop, below the first: its terminals are listed in the rail only. */
export interface FixedDesktop {
  id: string;
  name: string;
  terminals: FixedTerminal[];
}

/** Desktops as people have them: named for the task, for the project itself, not at all, and one with no project. */
export function fixedDesktops(now: number): FixedDesktop[] {
  const claude = '--dangerously-skip-permissions';
  const agent = (id: string, of: ReturnType<typeof project>, state: 'needs-input' | 'working' | 'idle', name: string): FixedTerminal => ({
    id, name: `claude ${claude}`, command: 'claude', args: [claude],
    activity: { state, agent: 'claude', name, nameSource: 'title', title: name, commandLine: `claude ${claude}`, project: of,
      why: state === 'needs-input'
        ? { level: 'needs-you', rank: 0, headline: 'Needs you', ageStyle: 'headline', ageFrom: now - 2 * MIN }
        : state === 'working' ? { level: 'working', rank: 3, headline: 'Working', ageStyle: 'active' }
        : { level: 'idle', rank: 4, headline: 'Idle', ageStyle: 'trailing', ageFrom: now - 40 * MIN } } });
  return [
    { id: 'desk-2', name: 'Checkout rewrite', terminals: [
      agent('d2-a', project('storefront', 'feat/checkout'), 'needs-input', 'Move the cart to the new API'),
      agent('d2-b', project('storefront', 'fix/tax'), 'working', 'Round the tax per line') ] },
    { id: 'desk-3', name: 'Desktop 3', terminals: [
      agent('d3-a', project('dev-setup'), 'working', 'Pin the toolchain'),
      agent('d3-b', project('mapkit'), 'idle', 'Tile cache'),
      agent('d3-c', project('ledger'), 'idle', 'Rounding') ] },
    { id: 'desk-4', name: 'mapkit', terminals: [agent('d4-a', project('mapkit', 'feat/labels'), 'idle', 'Label placement')] },
    { id: 'desk-5', name: 'Notes', terminals: [
      { id: 'd5-a', name: 'htop', command: 'htop', args: [], activity: { state: 'unknown', name: 'htop', nameSource: 'command', commandLine: 'htop' } } ] }
  ];
}

/**
 * What of each row's leading name can be read without the mouse: the letters inside its two parts (RailName.svelte), by
 * the row's id. `lead` is where that name is, when the row has more than one.
 */
export const readableNames = (rows: Locator, lead = ''): Promise<Record<string, string[]>> => rows.evaluateAll((els, lead) => Object.fromEntries(els.map((e) => {
  const pair = e.querySelector('.pair')!.getBoundingClientRect();
  const parts = [...e.querySelectorAll<HTMLElement>(`${lead} .ph, ${lead} .pt`)].map((part) => {
    const text = document.createTreeWalker(part, NodeFilter.SHOW_TEXT).nextNode();
    const box = part.getBoundingClientRect();
    if (!text) return '';
    const inside = Array.from(text.textContent!, (_, i) => {
      const range = document.createRange();
      range.setStart(text, i);
      range.setEnd(text, i + 1);
      const r = range.getBoundingClientRect();
      return r.left >= box.left - 1 && r.right <= box.right + 1 && r.bottom <= pair.bottom + 2 ? text.textContent![i] : '';
    });
    // A cut part spends its last letter's room on the ellipsis.
    if (part.scrollWidth > part.clientWidth + 1) inside.splice(part.matches('.pt') ? inside.findIndex(Boolean) : inside.length - 1 - [...inside].reverse().findIndex(Boolean), 1);
    return inside.join('');
  });
  const { processId, rowKey } = (e as HTMLElement).dataset;
  return [processId ?? rowKey!, parts];
})), lead);

export interface FixedHost {
  terminals: FixedTerminal[];
  /** The first desktop's name. */
  desktop?: string;
  /** Desktops after the first. */
  desktops?: FixedDesktop[];
  /** `ui:pref:get` answers. */
  prefs?: Record<string, string>;
  /** Every message type the page sent (what the fake did not answer is found here). */
  seen: string[];
  /** Sends the page something the daemon would push. Set once the page is connected. */
  push?: (type: string, payload: Record<string, unknown>) => Promise<void>;
}

const daemonTerminals = (host: FixedHost) =>
  [...host.terminals, ...(host.desktops ?? []).flatMap((d) => d.terminals)].filter((t) => t.activity);

function answer(host: FixedHost, type: string, payload: Record<string, unknown>): Array<{ type: string; payload: Record<string, unknown> }> {
  const daemon = daemonTerminals(host);
  switch (type) {
    case 'desktop:restore':
      return [{ type: 'desktop:restored', payload: { desktops: [{
        id: DESKTOP_ID, name: host.desktop ?? 'Client work', sortOrder: 0, isActive: true, createdAt: new Date().toISOString(), homeHostKey: 'local',
        dockColumns: [{ id: 'main', type: 'preview' }, { id: 'icons', type: 'compact' }],
        attachments: [],
        processes: [
          { id: 'p-cli', name: 'workbench', type: 'powershell', command: 'pwsh', role: 'cli', isForeground: true, sortOrder: 0 },
          ...host.terminals.map((t, i) => ({
            id: t.id, name: t.name, nameSource: 'auto', type: t.type ?? 'pty', command: t.command, args: t.args ?? null,
            sortOrder: i + 1, placement: { kind: 'drawer', column: t.column ?? 'main' },
            ...(t.activity ? { daemonProcessId: t.id, daemonInstanceId: INSTANCE, sessionKey: 'p-cli', cwd: '/srv/work' } : {})
          }))
        ]
      }, ...(host.desktops ?? []).map((d, i) => ({
        id: d.id, name: d.name, sortOrder: i + 1, isActive: false, createdAt: new Date().toISOString(), homeHostKey: 'local', attachments: [],
        processes: [
          { id: `${d.id}-cli`, name: 'workbench', type: 'powershell', command: 'pwsh', role: 'cli', isForeground: true, sortOrder: 0 },
          ...d.terminals.map((t, j) => ({ id: t.id, name: t.name, nameSource: 'auto', type: 'pty', command: t.command, args: t.args ?? null,
            sortOrder: j + 1, placement: { kind: 'drawer', column: 'main' }, daemonProcessId: t.id, daemonInstanceId: INSTANCE, sessionKey: `${d.id}-cli`, cwd: '/srv/work' }))
        ]
      }))] } }];
    case 'ui:pref:get': {
      const key = String(payload.key);
      return [{ type: 'ui:pref:value', payload: { key, value: host.prefs?.[key] ?? null } }];
    }
    case 'sm:connect':
      return [{ type: 'sm:connected', payload: { sessionManagerId: FIXED_SM, cwd: '/srv/work', env: { home: '/srv' }, shell: 'pwsh',
        connectionKey: 'local', hostLabel: 'workbench', computerName: 'workbench', daemonInstanceId: INSTANCE } }];
    case 'session:create':
      return [{ type: 'session:created', payload: { sessionId: 's-1', id: 's-1', sessionManagerId: FIXED_SM, cwd: '/srv/work', processId: payload.processId } }];
    case 'sm:list-processes':
      return [{ type: 'sm:processes', payload: { sessionManagerId: FIXED_SM,
        processes: daemon.map((t) => ({ id: t.id, command: t.command, args: t.args ?? [], state: 'running', usePty: true })),
        verdicts: Object.fromEntries(daemon.map((t) => [t.id, { verdict: 'alive' }])) } }, ...activityPushes(host)];
    case 'process:attach':
      return [{ type: 'process:attached', payload: { processId: payload.processId, sessionManagerId: FIXED_SM, daemonInstanceId: INSTANCE, state: 'running' } }];
    case 'process:listActivity':
      return [{ type: `${type}:result`, payload: { processes: daemon.map((t) => ({ processId: t.id, sessionManagerId: FIXED_SM, ...t.activity })) } }];
    case 'process:preview':
      return [{ type: `${type}:result`, payload: { previews: Object.fromEntries(daemon.filter((t) => t.screen).map((t) => {
        const lines = [...t.screen!, ...Array(Math.max(0, 20 - t.screen!.length)).fill('')];
        return [t.id, { lines: t.screen!.slice(-4), screen: { cols: 78, rows: lines.length, lines } }];
      })) } }];
    default:
      // As an older host refuses what it does not know: every caller has an answer for that.
      return [{ type: `${type}:error`, payload: { error: `Method not found: ${type}` } }];
  }
}

/** What the daemon says of each terminal, as it pushes it (`process:activity`). */
export function activityPushes(host: FixedHost): Array<{ type: string; payload: Record<string, unknown> }> {
  return daemonTerminals(host)
    .map((t) => ({ type: 'process:activity', payload: { processId: t.id, sessionManagerId: FIXED_SM, ...t.activity } }));
}

/** Answers the page's socket from `host`. Call before `goto`. */
export async function routeFixedHost(page: Page, host: FixedHost): Promise<void> {
  await page.routeWebSocket(/\/ws(\?.*)?$/, (ws: WebSocketRoute) => {
    host.push = async (type, payload) => { ws.send(JSON.stringify({ type, payload: { sessionManagerId: FIXED_SM, ...payload } })); };
    ws.onMessage((raw) => {
      let msg: { type?: string; payload?: Record<string, unknown> };
      try { msg = JSON.parse(String(raw)); } catch { return; }
      if (!msg.type) return;
      host.seen.push(msg.type);
      const payload = msg.payload ?? {};
      const correlationId = payload.correlationId;
      if (typeof correlationId !== 'string') return;
      const requestId = payload.requestId ?? correlationId;
      for (const r of answer(host, msg.type, payload)) {
        // A push is no answer: it carries no id.
        const ids = r.type === 'process:activity' ? {} : { correlationId, requestId };
        ws.send(JSON.stringify({ type: r.type, payload: { ...r.payload, ...ids } }));
      }
    });
  });
}
