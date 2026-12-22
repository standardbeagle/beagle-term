import { describe, expect, it } from 'vitest';
import { fallbackName, inboxCardModel, phoneCardModel, terminalDescriptor, type TerminalRecord } from './terminal-descriptor';
import { cardIdentity } from './card-identity';

const NOW = 1_800_000_000_000;

/** A Claude session as the daemon describes it: named by its topic, at work for 12 minutes, holding six shells. */
const CLAUDE: TerminalRecord = {
  name: 'ok, deploy to the tablet once both land',
  nameSource: 'title',
  commandLine: 'claude --dangerously-skip-permissions -c',
  agent: 'claude',
  title: '✳ ok, deploy to the tablet once both land',
  project: { name: 'beagle-term', branch: 'main' },
  host: 'buildhost2',
  hostTitle: 'buildhost2 (devbox-7f3a) · beagle@buildhost2:22',
  stateLabel: 'Working',
  stateSince: NOW - 90_000,
  turnStartedAt: NOW - 12 * 60_000,
  status: 'Running the vitest suite',
  background: { shells: 6, monitors: 1 }
};

describe('terminalDescriptor — one description for every card', () => {
  it('gives an agent record its name, context, time on task, work ongoing and current activity', () => {
    const d = terminalDescriptor(CLAUDE, NOW);
    expect(d.name).toBe('ok, deploy to the tablet once both land');
    expect(d.context).toBe('beagle-term (main) · Claude Code');
    expect(d.timeOnTask).toBe(12 * 60_000);
    expect(d.work).toBe('6 shells, 1 monitor');
    expect(d.activity).toBe('Running the vitest suite');
    expect(d.host).toBe('buildhost2');
    // The command line is detail, never the headline.
    expect(d.command).toBe('claude --dangerously-skip-permissions -c');
  });

  it('prefers the agent\'s own words for its activity, else says its state and for how long', () => {
    const quiet = terminalDescriptor({ ...CLAUDE, status: null, programStatus: null, evidence: null }, NOW);
    expect(quiet.activity).toBeNull();
    expect(inboxCardModel(quiet).activity).toBe('working 1m');
    expect(terminalDescriptor({ ...CLAUDE, status: null, programStatus: 'Rebasing onto main' }, NOW).activity).toBe('Rebasing onto main');
  });

  it('the desktop Inbox card shows all of it, on its own lines', () => {
    const card = inboxCardModel(terminalDescriptor(CLAUDE, NOW));
    expect(card).toMatchObject({
      headline: 'ok, deploy to the tablet once both land',
      context: 'beagle-term (main) · Claude Code',
      activity: 'Running the vitest suite',
      onTask: 'on task 12m',
      work: '6 shells, 1 monitor',
      host: 'buildhost2',
      detail: 'claude --dangerously-skip-permissions -c'
    });
  });

  it('the phone card and the desktop Inbox card read the same headline, context and host for one record', () => {
    const d = terminalDescriptor(CLAUDE, NOW);
    const inbox = inboxCardModel(d);
    const phone = phoneCardModel(d);
    expect([phone.headline, phone.context, phone.host]).toEqual([inbox.headline, inbox.context, inbox.host]);
    // Compact: one line, the agent's own words first.
    expect(phone.line).toBe('Running the vitest suite');
    expect(phoneCardModel(terminalDescriptor({ ...CLAUDE, status: null }, NOW)).line).toBe('on task 12m');
  });

  it('the phone card header (card-identity) names it as the desktop card does', () => {
    const identity = cardIdentity({
      project: 'beagle-term', branch: 'main', folder: null, agent: 'claude', program: CLAUDE.commandLine,
      host: 'buildhost2', desktop: 'buildhost2', given: null, pane: null, startedAt: null,
      name: CLAUDE.name, nameSource: CLAUDE.nameSource
    });
    const inbox = inboxCardModel(terminalDescriptor(CLAUDE, NOW));
    expect(identity.headline).toBe(inbox.headline);
    expect(identity.context).toBe(inbox.context);
    // A desktop named after its host is not printed twice: the host is the chip alone.
    expect(identity.host).toBe('buildhost2');
    expect(identity.secondary).toEqual([]);
  });
});

describe('fallbackName — the daemon\'s precedence, for a daemon too old to name it', () => {
  it('orders the user\'s name, the agent\'s title, agent · project, a short command, the shell', () => {
    expect(fallbackName({ given: 'release work', agent: 'claude', title: 'Fix it', commandLine: 'claude' }).name).toBe('release work');
    expect(fallbackName({ agent: 'claude', title: '✳ Fix the login flow', commandLine: 'claude -c' })).toEqual({ name: 'Fix the login flow', source: 'title' });
    expect(fallbackName({ agent: 'claude', title: 'Claude Code', commandLine: 'cdsp', project: { name: 'beagle-term' } }))
      .toEqual({ name: 'Claude Code · beagle-term', source: 'agent' });
    expect(fallbackName({ commandLine: 'node idle.js' })).toEqual({ name: 'node idle.js', source: 'command' });
    expect(fallbackName({ commandLine: 'pwsh -NoLogo' })).toEqual({ name: 'PowerShell', source: 'shell' });
    // A shell's own title (`user@host: ~/dir`) never names it.
    expect(fallbackName({ commandLine: 'bash', title: 'beagle@buildhost2: ~/work' }).name).toBe('bash');
  });

  it('a name that is only a command line is its program and first words, with the whole line kept for the tooltip', () => {
    const line = '/srv/tools/claude-ask-3.sh --config=/srv/checkouts/payments/config/production.yaml --resume 5f2c';
    const d = terminalDescriptor({ ...CLAUDE, agent: null, name: 'claude-ask-3.sh …heckouts/pay…', nameSource: 'command', commandLine: line }, NOW);
    expect(d.name).toBe('claude-ask-3');
    expect(d.command).toBe(line);
    expect(terminalDescriptor({ ...CLAUDE, agent: null, name: 'npm run dev', nameSource: 'command', commandLine: 'npm run dev' }, NOW))
      .toMatchObject({ name: 'npm run dev', command: null });
  });

  it('is what the descriptor uses when the record carries no daemon name', () => {
    const d = terminalDescriptor({ ...CLAUDE, name: 'claude --dangerously-skip-permissions -c', nameSource: null, title: 'Claude Code' }, NOW);
    expect(d.name).toBe('Claude Code · beagle-term');
  });
});

describe('agent display names have one source: the dock table', () => {
  it('the daemon names an agent with exactly the words the dock uses (TerminalNaming.AgentNames)', async () => {
    const { readFileSync } = await import('node:fs');
    const { resolve } = await import('node:path');
    const { agentFace } = await import('./dock-identity');
    const cs = readFileSync(resolve(__dirname, '../../../../BeagleTerm.SessionServer/TerminalNaming.cs'), 'utf8');
    const table = cs.slice(cs.indexOf('AgentNames = new('), cs.indexOf('};', cs.indexOf('AgentNames = new(')));
    const pairs = [...table.matchAll(/\["([^"]+)"\] = "([^"]+)"/g)].map((m) => [m[1], m[2]]);
    expect(pairs.length).toBeGreaterThan(10);
    for (const [key, word] of pairs) expect(word, key).toBe(agentFace(key).label);
  });
});
