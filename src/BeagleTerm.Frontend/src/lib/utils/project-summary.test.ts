import { describe, it, expect } from 'vitest';
import {
  agoText, countBadges, durationText, mergeProjects, onlyHosts, parseSummaryHosts, projectActivityState, promptHeadline, runBars, runText,
  terminalActivityState, timeShares, waitingReason, waitingTerminals, worstState
} from './project-summary';
import { fixtureReply, NOW } from '$lib/components/project/project-fixtures';

describe('project summary: parsing', () => {
  it('keeps every host, the failed one with its error, and drops what is not a project', () => {
    const reply = fixtureReply();
    (reply.hosts[0].summary!.projects as unknown[]).push({ name: 'no key' }, 42);
    const hosts = parseSummaryHosts(reply);
    expect(hosts.map((h) => h.hostKey)).toEqual(['local', 'wsl:Ubuntu', 'ssh:old']);
    expect(hosts[0].summary!.projects.map((p) => p.name)).toEqual(['web', 'api']);
    expect(hosts[2]).toMatchObject({ summary: null, unsupported: true });
    expect(hosts[2].error).toContain('too old');
  });

  it('survives a hostile or empty reply', () => {
    expect(parseSummaryHosts(null)).toEqual([]);
    expect(parseSummaryHosts({ hosts: [{ hostKey: 'x', summary: { projects: [{ key: 'k', name: 'n', state: 'bogus', counts: 'x' }] } }] })[0]
      .summary!.projects[0]).toMatchObject({ state: 'unknown', counts: { terminals: 0 }, terminals: [], turns: [] });
  });
});

describe('project summary: merging hosts', () => {
  const projects = mergeProjects(parseSummaryHosts(fixtureReply()));

  it('merges an origin key across hosts and keeps a repo key its host\'s; the one that needs you leads', () => {
    expect(projects.map((p) => p.key)).toEqual(['origin:github.com/acme/web', 'local:local|/w/api']);
    const web = projects[0];
    expect(web.parts.map((p) => p.hostKey)).toEqual(['local', 'wsl:Ubuntu']);
    expect(web.state).toBe('needs-input');
  });

  it('adds up counts, time and resources; concatenates rows tagged by host', () => {
    const web = projects[0];
    expect(web.counts).toMatchObject({ terminals: 3, agents: 2, agentsWorking: 1, agentsNeedsInput: 1, unreadNotices: 2, operationsFailed: 1 });
    expect(web.timing).toMatchObject({ workingMs: 600_000, needsInputMs: 240_000, activeSinceMs: NOW - 7_200_000,
      lastNeedsInputAtMs: NOW - 240_000, needsInputSinceMs: NOW - 240_000 });
    expect(web.resources).toEqual({ measured: true, cpuPercent: 30, rssBytes: 250 * 1024 * 1024, ports: [3000, 5173] });
    expect(web.terminals.map((t) => `${t.hostKey}/${t.processId}`)).toEqual(['local/claude-1', 'local/sh-1', 'wsl:Ubuntu/codex-1']);
    expect(web.checks.recent.map((r) => r.id)).toEqual(['w1', 'r3', 'r2', 'r1']);
    expect(web.features.map((f) => f.branch)).toEqual(['main', 'feat/login']);
  });

  it('makes a view again from the hosts that are still there', () => {
    const web = projects[0];
    expect(onlyHosts(web, ['local', 'wsl:Ubuntu', 'ssh:other'])).toBe(web);
    const here = onlyHosts(web, ['local'])!;
    expect(here.terminals.map((t) => `${t.hostKey}/${t.processId}`)).toEqual(['local/claude-1', 'local/sh-1']);
    expect([here.key, here.counts.terminals]).toEqual([web.key, 2]);
    expect(onlyHosts(web, ['ssh:other'])).toBeNull();
  });

  it('a view made again still names only the host that held its prompt text back', () => {
    const reply = fixtureReply();
    reply.hosts[0].summary!.promptsShown = true;
    reply.hosts[1].summary!.promptsShown = false;
    const web = mergeProjects(parseSummaryHosts(reply))[0];
    const heldBy = (hostKey: string) => onlyHosts(web, [hostKey])!.promptsHeldBy.map((h) => h.hostKey);
    expect(web.promptsHeldBy.map((h) => h.hostKey)).toEqual(['wsl:Ubuntu']);
    expect(heldBy('local')).toEqual([]);
    expect(heldBy('wsl:Ubuntu')).toEqual(['wsl:Ubuntu']);
  });
});

describe('project summary: the same check on two hosts', () => {
  it('keeps both, each with its host', () => {
    const reply = fixtureReply();
    const [here, there] = [reply.hosts[0].summary!.projects[0], reply.hosts[1].summary!.projects[0]];
    Object.assign(there.checks, { recent: [{ ...here.checks.recent[1], startedAtMs: NOW - 5_000 }], trends: here.checks.trends, flaky: here.checks.flaky });
    const { recent, trends, flaky } = mergeProjects(parseSummaryHosts(reply))[0].checks;
    expect(recent.map((r) => `${r.hostKey}/${r.id}`)).toEqual(['wsl:Ubuntu/r2', 'local/r3', 'local/r2', 'local/r1']);
    expect(runBars(recent).map((b) => b.title.includes('Ubuntu'))).toEqual([false, false, false, true]);
    expect(trends.map((t) => `${t.hostKey}/${t.tool}`)).toEqual(['local/vitest', 'wsl:Ubuntu/vitest']);
    expect(flaky.map((f) => `${f.hostKey}/${f.name}`)).toEqual(['local/Login.retries', 'wsl:Ubuntu/Login.retries']);
  });
});

describe('project summary: one computer connected twice', () => {
  const twice = (daemonInstanceId: string) => {
    const reply = fixtureReply();
    const [here] = reply.hosts;
    const again = { ...here, hostKey: 'ssh:me@10.0.0.5', label: '10.0.0.5', summary: { ...here.summary!, daemonInstanceId } };
    return mergeProjects(parseSummaryHosts({ hosts: [here, again] }));
  };

  it('counts it once, and a project without an origin still opens by either connection', () => {
    const [web, ...rest] = twice('d1');
    expect(web.parts.map((p) => p.hostKey)).toEqual(['local']);
    expect(web.counts.operationsFailed).toBe(1);
    expect(rest.map((p) => p.key).sort()).toEqual(['local:local|/w/api', 'local:ssh:me@10.0.0.5|/w/api']);
  });

  it('two daemons, or ones that do not say who they are, are two hosts', () => {
    expect(twice('d9')[0].parts).toHaveLength(2);
    expect(twice('')[0].parts).toHaveLength(2);
  });
});

describe('project summary: the shared vocabulary', () => {
  it('maps a project onto the ring states, never stalled', () => {
    const base = { state: 'idle' as const, counts: { agentsNeedsInput: 0, agentsWorking: 0, checksRunning: 0, operationsRunning: 0 } as never };
    expect(projectActivityState(base)).toBe('ready');
    expect(projectActivityState({ ...base, state: 'working' })).toBe('working');
    expect(projectActivityState({ ...base, counts: { agentsNeedsInput: 0, agentsWorking: 0, checksRunning: 1, operationsRunning: 0 } as never })).toBe('working');
    expect(projectActivityState({ ...base, state: 'needs-input' })).toBe('needs-input');
    expect(projectActivityState({ ...base, state: 'working' }, false)).toBe('disconnected');
    expect(terminalActivityState('needs-input')).toBe('needs-input');
    expect(terminalActivityState('unknown')).toBe('ready');
    expect(worstState(['idle', 'working', 'unknown'])).toBe('working');
    expect(worstState([])).toBe('unknown');
  });
});

describe('project summary: words and marks', () => {
  it('formats durations and ages', () => {
    expect(durationText(45_000)).toBe('45s');
    expect(durationText(3 * 3_600_000 + 12 * 60_000)).toBe('3h 12m');
    expect(durationText(null)).toBe('–');
    expect(agoText(NOW - 300_000, NOW)).toBe('5m ago');
    expect(agoText(null, NOW)).toBe('');
  });

  // Decision 7: words, not `1/1A 1T`; the terminal count is in the agents badge's tooltip.
  it('badges lead with what needs the user, and say how many agents in words', () => {
    const web = mergeProjects(parseSummaryHosts(fixtureReply()))[0];
    expect(countBadges(web.counts).map((b) => b.id)).toEqual(['waiting', 'notices', 'agents', 'running', 'failed']);
    expect(countBadges({ terminals: 1, agents: 0 } as never).map((b) => b.text)).toEqual(['1 terminal']);
    expect(countBadges({ terminals: 3, agents: 2, agentsWorking: 1 } as never).find((b) => b.id === 'agents'))
      .toMatchObject({ text: '2 agents', label: '1 of 2 agents working · 3 terminals' });
  });

  it('bars are oldest first, as tall as their duration, a running one a stub', () => {
    const bars = runBars(mergeProjects(parseSummaryHosts(fixtureReply()))[0].checks.recent);
    expect(bars.map((b) => b.state)).toEqual(['passed', 'failed', 'passed', 'running']);
    expect(bars[1].height).toBe(1);
    expect(bars[3].height).toBe(0.25);
  });

  it('shares add to 100 and a headline is the first line', () => {
    expect(timeShares({ workingMs: 1, needsInputMs: 1, idleMs: 1 })).toEqual({ working: 33, needsInput: 33, idle: 34 });
    expect(timeShares({ workingMs: 0, needsInputMs: 0, idleMs: 0 })).toEqual({ working: 0, needsInput: 0, idle: 0 });
    expect(promptHeadline('\n  fix it\nmore')).toBe('fix it');
    expect(promptHeadline(null)).toBe('(prompt not shown)');
    expect(promptHeadline('x'.repeat(200), 10)).toHaveLength(10);
  });
});

describe('project summary: what waits on the user', () => {
  const [web, api] = mergeProjects(parseSummaryHosts(fixtureReply()));

  it('says the question the daemon read, and nothing for a project where nothing waits', () => {
    expect(waitingTerminals(web).map((t) => t.processId)).toEqual(['codex-1']);
    expect(waitingReason(web)).toBe('Trust this folder?');
    expect(waitingTerminals(api)).toEqual([]);
    expect(waitingReason(api)).toBeNull();
  });

  it('puts the longest wait first, one with no known start last, and counts the rest', () => {
    const base = waitingTerminals(web)[0];
    const at = (processId: string, stateSinceMs: number | null) => ({ ...base, processId, stateSinceMs });
    const p = { terminals: [at('none', null), at('new', NOW - 1_000), at('old', NOW - 9_000)] };
    expect(waitingTerminals(p).map((t) => t.processId)).toEqual(['old', 'new', 'none']);
    expect(waitingReason(p)).toBe('Trust this folder? (and 2 more)');
  });
});

describe('project summary: a run that was cut off', () => {
  it('keeps its state off the wire, and says it in words', () => {
    const reply = fixtureReply();
    reply.hosts[0].summary!.projects[0].checks.recent[0].state = 'cut-off';
    const [r] = parseSummaryHosts(reply)[0].summary!.projects[0].checks.recent;
    expect(r.state).toBe('cut-off');
    expect(runText(r)).toContain('cut off, not run again');
  });
});
