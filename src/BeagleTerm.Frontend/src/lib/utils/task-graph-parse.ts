/** `backlog.graph` as it came over the wire, checked: a daemon of another version may leave out or add. */
import { isObj, list, num, numOrNull, obj, str, strOrNull, strings, type Fields } from './project-plan-parse';
import type { GraphTask, TaskGraphResult } from '$lib/types/task-graph';

function parseTask(t: Fields): GraphTask | null {
  if (typeof t.id !== 'string' || typeof t.project !== 'string') return null;
  const run = isObj(t.run) && typeof t.run.machine === 'string' ? t.run : null;
  const d = isObj(t.difference) ? t.difference : null;
  return {
    id: t.id, project: t.project, projectName: str(t.projectName), title: str(t.title) || t.id, kind: str(t.kind, 'other'), state: str(t.state, 'waits'),
    solved: typeof t.solved === 'boolean' ? t.solved : null, reason: strOrNull(t.reason), holds: num(t.holds), agent: strOrNull(t.agent), model: strOrNull(t.model),
    priority: str(t.priority, 'normal'), host: strOrNull(t.host),
    run: run && { machine: str(run.machine), state: str(run.state, 'running'), label: str(run.label) || 'a run', waitingOn: strOrNull(run.waitingOn), startsAt: numOrNull(run.startsAt), endsAt: numOrNull(run.endsAt) },
    needsKind: strOrNull(t.needsKind), createdAt: num(t.createdAt), startedAt: numOrNull(t.startedAt), endedAt: numOrNull(t.endedAt),
    difference: d && { unplanned: strings(d.unplanned), unplannedTotal: num(d.unplannedTotal), untouched: strings(d.untouched), untouchedTotal: num(d.untouchedTotal) }
  };
}

export function parseTaskGraph(v: unknown): TaskGraphResult {
  const g = obj(v);
  return {
    at: num(g.at), tasks: list(g.tasks, parseTask),
    waits: list(g.waits, (w) => (typeof w.from !== 'string' || typeof w.to !== 'string' ? null : { from: w.from, to: w.to, kind: str(w.kind, 'result'), open: w.open === true, files: numOrNull(w.files) })),
    chains: list(g.chains, (c) => ({ project: strOrNull(c.project), holds: num(c.holds), ids: strings(c.ids) }))
  };
}
