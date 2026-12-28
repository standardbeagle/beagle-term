/**
 * Test each commit, in the rebase preview: what runs on the host now, and what it said about each commit. The host keeps both, so a
 * closed panel, or another window, finds them again; only the command is kept in this browser, for the next time.
 */
import type { GitClient } from '$lib/stores/git';
import { causeWords, parseRunOutcome, type RunOutcome } from '$lib/utils/run-outcome';
import { count, str, type HistoryPreview, type ResultRow } from './git-history';

export interface TestCommand { command: string; first: string }
export interface TestResult { tree: string; outcome: RunOutcome; tail: string; at: number }
interface TestRun extends TestCommand { phase: string; total: number; finished: number; tree: string | null; problem: string | null; tail: string }

/** What the row of a commit says. `none` is only said beside commits that have a result. */
export type Mark = 'passed' | 'failed' | 'not-run' | 'testing' | 'none';

const KEY = 'beagle.history-test.v1';
const MAX_KEPT = 50;

function kept(): [string, TestCommand][] {
  try {
    const value: unknown = JSON.parse(localStorage.getItem(KEY) ?? '[]');
    return (Array.isArray(value) ? value : []).filter((e): e is [string, TestCommand] =>
      Array.isArray(e) && typeof e[0] === 'string' && typeof e[1]?.command === 'string' && typeof e[1]?.first === 'string');
  } catch {
    return [];
  }
}

function keep(repository: string, command: TestCommand): void {
  try {
    localStorage.setItem(KEY, JSON.stringify([...kept().filter(([r]) => r !== repository), [repository, command]].slice(-MAX_KEPT)));
  } catch {
    // Full or refused: it is typed again the next time.
  }
}

const same = (a: TestCommand, b: TestCommand): boolean => a.command === b.command && a.first === b.first;

function extractRun(value: unknown): TestRun | null {
  const r = value as Record<string, unknown> | null | undefined;
  if (!r || typeof r !== 'object' || !str(r.phase)) return null;
  return {
    command: str(r.command), first: str(r.first), phase: str(r.phase), total: Number(r.total) || 0, finished: Number(r.finished) || 0,
    tree: str(r.tree) || null, problem: str(r.problem) || null, tail: str(r.tail),
  };
}

export class Tester {
  /** What stands in the fields. */
  command = $state('');
  first = $state('');
  working = $state(false);
  error = $state<string | null>(null);
  run = $state.raw<TestRun | null>(null);
  private results = $state.raw<ReadonlyMap<string, TestResult>>(new Map());
  /** The command that the results on screen are of. */
  private about = $state.raw<TestCommand | null>(null);
  private asked = 0;

  constructor(private readonly client: () => GitClient, private readonly preview: () => HistoryPreview | null) {
    const last = kept().find(([r]) => r === this.repository)?.[1];
    if (last) {
      this.about = last;
      this.command = last.command;
      this.first = last.first;
    }
  }

  private get repository(): string { return this.client().target?.repoPath ?? ''; }
  private get typed(): TestCommand { return { command: this.command.trim(), first: this.first.trim() }; }

  /** A run is on its way, also one for another command, from another window. */
  readonly active = $derived(this.run !== null && this.run.phase !== 'done');
  readonly stopping = $derived(this.run?.phase === 'stopping');
  /** The results on screen are of what stands in the fields. */
  readonly current = $derived(this.about !== null && same(this.about, this.typed));
  readonly trees = $derived.by(() => [...new Set(this.preview()?.resultCommits?.map((c) => c.tree) ?? [])]);

  resultOf(row: ResultRow): TestResult | null {
    const tree = this.treeOf(row);
    return (tree && this.results.get(tree)) || null;
  }

  markOf(row: ResultRow): Mark | null {
    const tree = this.treeOf(row);
    if (!tree || !this.about) return null;
    if (this.active && this.run!.tree === tree && same(this.run!, this.about)) return 'testing';
    const outcome = this.results.get(tree)?.outcome.outcome;
    if (outcome) return outcome === 'passed' ? 'passed' : outcome === 'failed-verdict' ? 'failed' : 'not-run';
    return this.results.size || (this.active && same(this.run!, this.about)) ? 'none' : null;
  }

  private treeOf(row: ResultRow): string | null {
    return this.preview()?.resultCommits?.find((c) => c.from.some((h) => row.sources.some((s) => s.hash === h)))?.tree ?? null;
  }

  /** How many commits of the result each mark has. */
  readonly tally = $derived.by(() => {
    const all = this.preview()?.resultCommits ?? [];
    const of = (kinds: readonly string[]): number => all.filter((c) => kinds.includes(this.results.get(c.tree)?.outcome.outcome ?? '')).length;
    const passed = of(['passed']);
    const failed = of(['failed-verdict']);
    return { all: all.length, passed, failed, left: all.length - passed - failed };
  });

  /** Beside Apply; null without a result. It never keeps anyone from applying. */
  readonly verdict = $derived.by(() => {
    const { all, passed, failed, left } = this.tally;
    if (!passed && !failed) return null;
    if (failed) return `${failed} of ${count(all, 'commit')} ${failed === 1 ? 'fails' : 'fail'}.`;
    return left ? `${passed} of ${count(all, 'commit')} ${passed === 1 ? 'passes' : 'pass'}, the rest is not tested.` : `${all === 1 ? 'The commit passes' : `All ${all} commits pass`}.`;
  });

  /** Reads where the run is and what is known about the commits on screen. */
  async read(): Promise<void> {
    const about = this.about;
    const branch = this.preview()?.branch;
    if (!about || !this.trees.length) return;
    const mine = ++this.asked;
    const outcome = await this.client().call<Record<string, unknown>>('git:historyTestResults', { ...wire(about), trees: this.trees, ...(branch ? { branch } : {}) });
    if (mine !== this.asked) return;
    // Asked again a moment later while a run goes on, so one lost answer is not a problem to show.
    if (!outcome.ok) return;
    this.run = extractRun(outcome.value.run);
    this.results = new Map((Array.isArray(outcome.value.results) ? outcome.value.results : []).flatMap((r: Record<string, unknown>) => {
      const read = parseRunOutcome(r);
      return read && str(r.tree) ? [[str(r.tree), { tree: str(r.tree), outcome: read, tail: str(r.tail), at: Date.parse(str(r.at)) }] as const] : [];
    }));
  }

  async start(again: boolean): Promise<void> {
    const p = this.preview();
    const command = this.typed;
    if (this.working || this.active || !command.command || !p?.head) return;
    this.working = true;
    this.error = null;
    const outcome = await this.client().call<Record<string, unknown>>('git:historyTest', {
      ...wire(command), head: p.head, ontoHash: p.ontoHash, version: p.draft?.version ?? 0, again,
      ...(p.onto === null ? {} : { onto: p.onto }),
      ...(p.remembered === null ? {} : { remembered: p.remembered }),
      ...(p.uncommitted === null ? {} : { uncommitted: p.uncommitted }),
    });
    this.working = false;
    if (!outcome.ok) { this.error = outcome.error.message; return; }
    if (!this.about || !same(this.about, command)) this.results = new Map();
    this.about = command;
    this.run = extractRun(outcome.value.run);
    keep(this.repository, command);
    await this.read();
  }

  async stop(): Promise<void> {
    if (this.working || !this.active) return;
    this.working = true;
    this.error = null;
    const branch = this.preview()?.branch;
    const outcome = await this.client().call('git:historyTestStop', branch ? { branch } : {});
    this.working = false;
    if (!outcome.ok) this.error = outcome.error.message;
    await this.read();
  }

  /** Where the run is, or why it ended early. */
  readonly status = $derived.by(() => {
    const run = this.run;
    if (!run) return null;
    const what = this.about && same(run, this.about) ? '' : ` with “${run.command}”`;
    switch (run.phase) {
      case 'preparing': return `Getting the commits ready${what}…`;
      case 'running': return `Testing commit ${Math.min(run.finished + 1, run.total)} of ${run.total}${what}…`;
      case 'stopping': return 'Stopping…';
    }
    return what || !run.problem ? null : problemText(run.problem);
  });

  /** What the first command, or git, said about that. */
  readonly said = $derived(!this.active && this.status ? this.run!.tail.trim() || null : null);
}

const wire = (c: TestCommand) => ({ command: c.command, ...(c.first ? { first: c.first } : {}) });

export function problemText(problem: string): string {
  switch (problem) {
    case 'stopped': return 'Stopped. What was tested before that still counts.';
    case 'changed': return 'Not started: the draft or your branch has changed since. Look at it again.';
    case 'no-room': return 'Stopped: less than 1 GB is free on the disk.';
    case 'first-failed': return 'The command to run once first failed, so nothing was tested.';
    case 'cannot-start': return 'Stopped: this machine could not start the command.';
    case 'cannot-prepare': return 'Stopped: git could not put the files of a commit into the test folder.';
    // Also a word this window does not know.
    default: return 'The tests ended early.';
  }
}

export function markText(mark: Mark, result: TestResult | null): string {
  switch (mark) {
    case 'passed': return 'passed';
    case 'failed': return 'failed';
    case 'testing': return 'testing…';
    case 'none': return 'not tested';
    case 'not-run': {
      const why = causeWords(result?.outcome);
      return why ? `could not run: ${why}` : 'could not run';
    }
  }
}
