/** What the Projects lens says of a project's runs, and how long ago something was. */
import type { ProjectGroup } from '$lib/utils/rail-projects';
import type { RunLine } from '$lib/utils/project-runs';
import { CUT_OFF_WORDS } from '$lib/utils/run-outcome';
import type { ProjectRow } from './project-rows';

/** "1 run failing, 2 running" for the project's name: what its info lines say, in a phrase. */
export function runsPhrase(g: ProjectGroup): string | null {
  // Failing tests are findings; "failing" is said only of runs the machinery failed.
  const failed = g.runs.filter((r) => r.state === 'failed' && r.alerts).length;
  const findings = g.runs.filter((r) => r.state === 'failed' && !r.alerts).length;
  const live = g.runs.filter((r) => r.state === 'running' || r.state === 'waiting').length;
  const parts = [failed ? `${failed} ${failed === 1 ? 'run' : 'runs'} failing` : '',
    findings ? `${findings} with findings` : '', live ? `${live} running` : ''].filter(Boolean);
  return parts.length ? parts.join(', ') : null;
}

const RUN_STATE_WORD: Record<RunLine['state'], string> = {
  running: 'running', waiting: 'waiting', passed: 'passed', failed: 'failed', cancelled: 'cancelled', 'cut-off': CUT_OFF_WORDS
};

/** A run line's text after its name: the counts when they say more than the state word. */
export function runText(run: RunLine): string {
  if (run.state === 'running' || run.state === 'waiting') return run.detail === 'running' ? RUN_STATE_WORD[run.state] : run.detail;
  if (run.detail === run.state) return RUN_STATE_WORD[run.state];
  return run.state === 'failed' || run.state === 'passed' ? run.detail : RUN_STATE_WORD[run.state];
}

export function runName(row: Extract<ProjectRow, { kind: 'run' }>, now: number): string {
  const r = row.run;
  const target = `Enter ${r.openHint}.`;
  const more = row.last && row.group.moreRuns ? `${row.group.moreRuns} more not shown` : null;
  return [`${r.kind} ${r.name}`, RUN_STATE_WORD[r.state], r.detail !== r.state && r.detail !== RUN_STATE_WORD[r.state] ? r.detail : null,
    agoText(new Date(r.endedAt ?? r.startedAt).toISOString(), now), more, target].filter(Boolean).join(', ');
}

/** "3m", "2h", "4d": the age at the end of a run line, as short as the rail needs. */
export function shortAgo(ms: number, now: number): string {
  const s = Math.max(0, (now - ms) / 1000);
  if (s < 60) return 'now';
  if (s < 3600) return `${Math.round(s / 60)}m`;
  if (s < 86400) return `${Math.round(s / 3600)}h`;
  return `${Math.round(s / 86400)}d`;
}

export function agoText(iso: string, now: number): string {
  const t = Date.parse(iso);
  if (Number.isNaN(t)) return 'some time ago';
  const s = Math.max(0, (now - t) / 1000);
  if (s < 90) return 'just now';
  if (s < 3600) return `${Math.round(s / 60)} min ago`;
  if (s < 86400 * 1.5) return `${Math.round(s / 3600)} h ago`;
  return `${Math.round(s / 86400)} days ago`;
}
