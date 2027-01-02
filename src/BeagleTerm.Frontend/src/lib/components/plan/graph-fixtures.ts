/** Made-up tasks for the picture: of two projects, in every state, with both kinds of waiting. Times are around `NOW` of plan-fixtures. */
import type { GraphTask, GraphWait, TaskGraphResult } from '$lib/types/task-graph';

const NOW = Date.UTC(2026, 2, 11, 15, 20);
const MIN = 60_000;
const ORCHARD = 'origin:github.com/acme/orchard-api';
const TIDEPOOL = 'origin:github.com/acme/tidepool';

export const graphTask = (id: string, title: string, o: Partial<GraphTask> = {}): GraphTask => ({
  id, project: ORCHARD, projectName: 'orchard-api', title, kind: 'feature', state: 'waits', solved: null, reason: null, holds: 0, agent: 'claude', model: 'opus',
  priority: 'normal', host: null, run: null, needsKind: null, createdAt: NOW - 600 * MIN, startedAt: null, endedAt: null, difference: null, ...o
});
export const needs = (from: string, to: string, open = true): GraphWait => ({ from, to, kind: 'result', open, files: null });
export const sameFiles = (from: string, to: string): GraphWait => ({ from, to, kind: 'files', open: true, files: 4 });

export const GRAPH_TASKS = {
  store: graphTask('b-store', 'One session store for every region', { kind: 'refactoring', state: 'running', holds: 4, host: 'cellar', startedAt: NOW - 90 * MIN,
    run: { machine: 'cellar', state: 'running', label: 'unit tests', waitingOn: null, startsAt: null, endsAt: NOW + 25 * MIN } }),
  passkeys: graphTask('b-passkeys', 'Passkey sign-in', { holds: 3, reason: 'It needs the result of "One session store for every region"' }),
  load: graphTask('b-load', 'Load test the new sign-in', { kind: 'test', reason: 'It needs the result of "Passkey sign-in"' }),
  guide: graphTask('b-guide', 'Write the sign-in guide', { kind: 'docs', model: 'sonnet', reason: 'It needs the result of "Passkey sign-in"' }),
  links: graphTask('b-links', 'Links in mails last one day', { kind: 'fix', reason: 'It changes the same files as "Passkey sign-in"' }),
  old: graphTask('b-old', 'Keep password sign-in for old accounts?', { state: 'needs-you', reason: 'Its plan has a question for you' }),
  prices: graphTask('b-prices', 'Round prices the same way everywhere', { kind: 'fix', state: 'ready', agent: 'agy', model: null }),
  limits: graphTask('b-limits', 'Rate limits per customer', { state: 'landing', startedAt: NOW - 240 * MIN, host: 'laptop' }),
  sync: graphTask('b-sync', 'Offline sync for the phone app', { project: TIDEPOOL, projectName: 'tidepool', state: 'running', host: 'laptop', holds: 1, startedAt: NOW - 30 * MIN }),
  maps: graphTask('b-maps', 'Maps without a connection', { project: TIDEPOOL, projectName: 'tidepool', reason: 'It needs the result of "Offline sync for the phone app"' }),
  done: graphTask('b-done', 'Shorter links in mails', { kind: 'fix', state: 'finished', solved: true, host: 'laptop', startedAt: NOW - 300 * MIN, endedAt: NOW - 120 * MIN,
    difference: { unplanned: ['src/mail/preview.ts'], unplannedTotal: 1, untouched: ['docs/mails.md'], untouchedTotal: 1 } }),
  earlier: graphTask('b-earlier', 'One place for the prices', { kind: 'refactoring', state: 'finished', solved: true, endedAt: NOW - 3000 * MIN })
};

export const taskGraph = (o: Partial<TaskGraphResult> = {}): TaskGraphResult => ({
  // Copies: a test changes the state of its own.
  at: NOW, tasks: structuredClone(Object.values(GRAPH_TASKS)),
  waits: [needs('b-store', 'b-passkeys'), needs('b-passkeys', 'b-load'), needs('b-passkeys', 'b-guide'), sameFiles('b-passkeys', 'b-links'), needs('b-sync', 'b-maps'), needs('b-earlier', 'b-prices', false)],
  chains: [{ project: null, holds: 4, ids: ['b-store', 'b-passkeys', 'b-load'] }, { project: ORCHARD, holds: 4, ids: ['b-store', 'b-passkeys', 'b-load'] }], ...o
});

/** `n` tasks in `projects` projects, in short chains: for how the picture bears many. */
export function manyTasks(n: number, projects = 4): TaskGraphResult {
  const states = ['running', 'waits', 'waits', 'ready', 'waits', 'needs-you'];
  const tasks = Array.from({ length: n }, (_, i) => graphTask(`m-${i}`, `Task ${i + 1} of the many that wait here`, { project: `folder:/p${i % projects}`, projectName: `project ${i % projects}`, state: states[i % states.length] }));
  // Every second one waits for the one before it in its project.
  const waits = tasks.flatMap((t, i) => (i >= projects && Math.floor(i / projects) % 3 > 0 ? [needs(`m-${i - projects}`, t.id)] : []));
  return { at: NOW, tasks, waits, chains: [] };
}
