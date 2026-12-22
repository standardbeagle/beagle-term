/** A two-host `project:summary` reply for the project view's tests (wire shape, as the backend relays it). */
export const NOW = Date.UTC(2026, 11, 7, 12, 0, 0);

const counts = (o: Record<string, number> = {}) => ({
  terminals: 0, agents: 0, agentsWorking: 0, agentsNeedsInput: 0, agentsIdle: 0, agentsUnknown: 0, unreadNotices: 0,
  operationsRunning: 0, operationsDone: 0, operationsFailed: 0, operationsCancelled: 0, checksRunning: 0, operationsWithFindings: 0, ...o
});

const timing = (o: Record<string, number | null> = {}) => ({
  activeSinceMs: NOW - 3_600_000, workingMs: 0, needsInputMs: 0, idleMs: 0, lastNeedsInputAtMs: null, needsInputSinceMs: null, ...o
});

const run = (id: string, state: string, ago: number, durationMs: number | null, passed = 0, failed = 0) => ({
  id, kind: 'test', tool: 'vitest', state, startedAtMs: NOW - ago, durationMs, passed, failed, skipped: 0, errors: 0, warnings: 0, processId: null
});

const terminal = (processId: string, state: string, agent: string | null, o: Record<string, unknown> = {}) => ({
  processId, name: processId, agent, state, branch: 'main', root: '/w/web', startedAtMs: NOW - 3_600_000, stateSinceMs: NOW - 60_000,
  cpuPercent: 10, rssBytes: 100 * 1024 * 1024, procs: 3, ports: [], workingMs: 60_000, needsInputMs: 0, idleMs: 0,
  lastNeedsInputAtMs: null, ...o
});

/** web: an origin key, so this computer's and the WSL host's parts merge. api: a repo key, this computer's only. */
export function fixtureReply(o: { prompts?: boolean } = {}) {
  const prompts = o.prompts ?? true;
  return {
    hosts: [
      {
        hostKey: 'local', label: 'This computer', kind: 'local', error: null,
        summary: {
          at: NOW, daemonInstanceId: 'd1', promptsShown: prompts, detail: false,
          projects: [
            {
              key: 'origin:github.com/acme/web', name: 'web', kind: 'git', state: 'working',
              timing: timing({ workingMs: 600_000, idleMs: 120_000, lastNeedsInputAtMs: NOW - 300_000 }),
              counts: counts({ terminals: 2, agents: 1, agentsWorking: 1, operationsFailed: 1 }),
              resources: { measured: true, cpuPercent: 25, rssBytes: 200 * 1024 * 1024, ports: [5173] },
              terminals: [terminal('claude-1', 'working', 'claude', { ports: [5173] }), terminal('sh-1', 'idle', null)],
              checks: {
                recent: [run('r3', 'passed', 60_000, 12_000, 40, 0), run('r2', 'failed', 600_000, 30_000, 38, 2), run('r1', 'passed', 900_000, 10_000, 40, 0)],
                trends: [{ kind: 'test', tool: 'vitest', runs: 3, passedRuns: 2, failedRuns: 1, medianDurationMs: 12_000, direction: 'improving',
                  outcomes: ['passed', 'failed', 'passed'], durationsMs: [10_000, 30_000, 12_000] }],
                flaky: [{ name: 'Login.retries', tool: 'vitest', failures: 1, runs: 3, lastFailedAtMs: NOW - 600_000 }]
              },
              features: [{ root: '/w/web', branch: 'main', isLinkedWorktree: false, agents: 1, terminals: 2,
                lastCommit: { sha: 'abc1234def', subject: 'fix login', atMs: NOW - 7_200_000 } }],
              turns: [
                { id: 'turn-2', processId: 'claude-1', agent: 'claude', promptAtMs: NOW - 120_000, prompt: prompts ? 'now run the tests' : null,
                  endedAtMs: null, outcome: 'running', files: [], filesTotal: 0, checkIds: ['r3'], operationIds: [], live: true },
                { id: 'turn-1', processId: 'claude-1', agent: 'claude', promptAtMs: NOW - 900_000, prompt: prompts ? 'fix the login bug\nit retries forever' : null,
                  endedAtMs: NOW - 500_000, outcome: 'finished', files: ['/w/web/login.ts'], filesTotal: 1, checkIds: ['r2'], operationIds: ['op-9'], live: true }
              ]
            },
            {
              key: 'repo:/w/api', name: 'api', kind: 'git', state: 'idle', timing: timing(), counts: counts({ terminals: 1 }),
              resources: { measured: false, cpuPercent: null, rssBytes: null, ports: [] },
              terminals: [terminal('sh-2', 'idle', null, { cpuPercent: null, rssBytes: null, procs: 0 })],
              checks: { recent: [], trends: [], flaky: [] }, features: [], turns: []
            }
          ]
        }
      },
      {
        hostKey: 'wsl:Ubuntu', label: 'Ubuntu', kind: 'wsl', error: null,
        summary: {
          at: NOW, daemonInstanceId: 'd2', promptsShown: prompts, detail: false,
          projects: [
            {
              key: 'origin:github.com/acme/web', name: 'web', kind: 'git', state: 'needs-input',
              timing: timing({ activeSinceMs: NOW - 7_200_000, needsInputMs: 240_000, lastNeedsInputAtMs: NOW - 240_000, needsInputSinceMs: NOW - 240_000 }),
              counts: counts({ terminals: 1, agents: 1, agentsNeedsInput: 1, unreadNotices: 2, checksRunning: 1 }),
              resources: { measured: true, cpuPercent: 5, rssBytes: 50 * 1024 * 1024, ports: [3000, 5173] },
              terminals: [terminal('codex-1', 'needs-input', 'codex', { why: { level: 'needs-you', rank: 0, headline: 'Waiting on you', detail: 'Permission: trust this folder', ageStyle: 'headline', ageFrom: NOW - 60_000 }, branch: 'feat/login', root: '/home/u/web-wt' })],
              checks: { recent: [run('w1', 'running', 30_000, null)], trends: [], flaky: [] },
              features: [{ root: '/home/u/web-wt', branch: 'feat/login', isLinkedWorktree: true, agents: 1, terminals: 1, lastCommit: null }],
              turns: []
            }
          ]
        }
      },
      { hostKey: 'ssh:old', label: 'old box', kind: 'workspace', error: 'This host\'s session server is too old', unsupported: true, summary: null }
    ]
  };
}
