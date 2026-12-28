/**
 * Test each commit, in the rebase preview: what runs on the host now, and what it said about each commit. The host keeps both, so a
 * closed panel, or another window, finds them again; only the command is kept in this browser, for the next time.
 */
import type { GitClient } from '$lib/stores/git';
import { causeWords, parseRunOutcome, type RunOutcome, type RunOutcomeKind } from '$lib/utils/run-outcome';
import { count, str, type HistoryPreview, type ResultRow } from './git-history';

export interface TestCommand { command: string; first: string }
export interface TestResult { tree: string; outcome: RunOutcome; tail: string; at: number }
interface TestRun extends TestCommand { phase: string; total: number; finished: number; tree: string | null; problem: string | null; tail: string }

/** What the row of a commit says. `none` is only said beside commits that have a result. */
export type Mark = 'passed' | 'failed' | 'not-run' | 'unclear' | 'testing' | 'none';

const MARKS: Record<RunOutcomeKind, Mark> = {
  passed: 'passed', 'failed-verdict': 'failed', 'infra-failed': 'not-run', cancelled: 'unclear', unknown: 'unclear',
};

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

function keep(place: string, command: TestCommand): void {
  try {
    localStorage.setItem(KEY, JSON.stringify([...kept().filter(([p]) => p !== place), [place, command]].slice(-MAX_KEPT)));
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
  /** Runs in this worktree for a branch it is no longer on. */
  others = $state.raw<{ branch: string; command: string }[]>([]);
  private results = $state.raw<ReadonlyMap<string, TestResult>>(new Map());
  /** The command that the results on screen are of. */
  private about = $state.raw<TestCommand | null>(null);
  private asked = 0;
  private reading = 0;
  private retried = false;

  /** @param place The repository and its host, to keep the command under; null while the host is not known. */
  constructor(
    private readonly client: () => GitClient, private readonly preview: () => HistoryPreview | null, private readonly place: () => string | null
  ) {}

  private get typed(): TestCommand { return { command: this.command.trim(), first: this.first.trim() }; }

  /** A run is on its way, also one for another command, from another window. */
  readonly active = $derived(this.run !== null && this.run.phase !== 'done');
  /** Something goes on here that has to be asked about again. */
  readonly busy = $derived(this.active || this.others.length > 0);
  readonly stopping = $derived(this.run?.phase === 'stopping');
  /** The results are of what stands in the fields. Else none is shown: it would read as one of the new command. */
  readonly current = $derived(this.about !== null && same(this.about, this.typed));
  readonly trees = $derived.by(() => [...new Set(this.preview()?.resultCommits?.map((c) => c.tree) ?? [])]);

  /** The command of the last time, where nothing is typed yet. */
  recall(): void {
    const place = this.place();
    if (!this.about && place) this.take(kept().find(([p]) => p === place)?.[1]);
  }

  private take(command: TestCommand | undefined): void {
    if (!command) return;
    this.about = command;
    if (this.typed.command || this.typed.first) return;
    this.command = command.command;
    this.first = command.first;
  }

  resultOf(row: ResultRow): TestResult | null {
    const tree = this.current ? this.treeOf(row) : null;
    return (tree && this.results.get(tree)) || null;
  }

  markOf(row: ResultRow): Mark | null {
    const tree = this.current ? this.treeOf(row) : null;
    if (!tree) return null;
    const mine = this.active && same(this.run!, this.typed);
    if (mine && this.run!.tree === tree) return 'testing';
    const outcome = this.results.get(tree)?.outcome.outcome;
    if (outcome) return MARKS[outcome];
    return this.results.size || mine ? 'none' : null;
  }

  private treeOf(row: ResultRow): string | null {
    return this.preview()?.resultCommits?.find((c) => c.from.some((h) => row.sources.some((s) => s.hash === h)))?.tree ?? null;
  }

  /** How many commits of the result passed, failed, and have neither. */
  readonly tally = $derived.by(() => {
    const all = this.preview()?.resultCommits ?? [];
    const of = (kind: string): number => (this.current ? all.filter((c) => this.results.get(c.tree)?.outcome.outcome === kind).length : 0);
    const [passed, failed] = [of('passed'), of('failed-verdict')];
    return { all: all.length, passed, failed, left: all.length - passed - failed };
  });

  /** Beside Apply; null without a result. It never keeps anyone from applying. */
  readonly verdict = $derived.by(() => {
    const { all, passed, failed, left } = this.tally;
    if (!passed && !failed) return this.current && this.results.size ? `No clear result for ${count(all, 'commit')}.` : null;
    if (!failed && !left) return all === 1 ? 'The commit passes.' : `All ${all} commits pass.`;
    const [some, one, more] = failed ? [failed, 'fails', 'fail'] : [passed, 'passes', 'pass'];
    return `${some} of ${count(all, 'commit')} ${some === 1 ? one : more}${left ? `, ${left} without a clear result` : ''}.`;
  });

  /** Not while an answer is on its way: a busy host can take longer than the time between two of these. */
  poll(): void {
    if (!this.reading) void this.read();
  }

  /** Reads where the run is and what is known about the commits on screen. Without a command yet, a run there brings its own. */
  async read(): Promise<void> {
    const about = this.about;
    const branch = this.preview()?.branch;
    // Also without commits to test: an agent's run can go on while the user's own draft has none, and has to be stopped here.
    if (!this.preview()?.canTest) return;
    const mine = ++this.asked;
    this.reading++;
    const outcome = await this.client().call<Record<string, unknown>>('git:historyTestResults', {
      ...(about ? wire(about) : {}), trees: this.trees, ...(branch ? { branch } : {}),
    });
    this.reading--;
    if (mine !== this.asked) return;
    if (!outcome.ok) {
      // While a run goes on it is asked again anyway.
      if (outcome.error.code === 'aborted' || this.busy || this.retried) return;
      this.retried = true;
      setTimeout(() => this.poll(), 3000);
      return;
    }
    this.retried = false;
    this.run = extractRun(outcome.value.run);
    this.others = (Array.isArray(outcome.value.others) ? outcome.value.others : [])
      .map((o: Record<string, unknown>) => ({ branch: str(o.branch), command: str(o.command) }));
    if (!about && this.run) this.take({ command: this.run.command, first: this.run.first });
    this.results = new Map((Array.isArray(outcome.value.results) ? outcome.value.results : []).flatMap((r: Record<string, unknown>) => {
      const read = parseRunOutcome(r);
      return read && str(r.tree) ? [[str(r.tree), { tree: str(r.tree), outcome: read, tail: str(r.tail), at: Date.parse(str(r.at)) }] as const] : [];
    }));
  }

  async start(again: boolean): Promise<void> {
    const p = this.preview();
    const command = this.typed;
    const place = this.place();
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
    if (!this.about || !same(this.about, command)) this.results = new Map();
    this.about = command;
    if (outcome.ok) {
      this.run = extractRun(outcome.value.run);
      if (place) keep(place, command);
      if (outcome.value.started === false) this.error = 'Another test is running on this branch, so yours was not started.';
    } else this.fail(outcome.error);
    // Also after an error: with a lost answer it can have started.
    await this.read();
  }

  async stop(branch = this.preview()?.branch ?? ''): Promise<void> {
    if (this.working || !this.busy) return;
    this.working = true;
    this.error = null;
    const outcome = await this.client().call('git:historyTestStop', branch ? { branch } : {});
    this.working = false;
    if (!outcome.ok) this.fail(outcome.error);
    await this.read();
  }

  /** The user froze the panel: nothing went wrong. */
  private fail(error: { code: string; message: string }): void {
    if (error.code !== 'aborted') this.error = error.message;
  }

  /** Where the run is, or why it ended early. One for other commands than those in the fields says so. */
  readonly status = $derived.by(() => {
    const run = this.run;
    if (!run) return null;
    const mine = same(run, this.typed);
    const what = mine ? '' : run.command !== this.typed.command ? ` with “${run.command}”` : run.first ? ` after “${run.first}”` : ' with nothing run first';
    switch (run.phase) {
      case 'preparing': return `Getting the commits ready${what}…`;
      case 'running': return `Testing commit ${Math.min(run.finished + 1, run.total)} of ${run.total}${what}…`;
      case 'stopping': return 'Stopping…';
    }
    return !mine || !run.problem ? null : problemText(run.problem);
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
    case 'cannot-prepare': return 'Stopped: git could not get the commits ready.';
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
    // It ran and did not pass, but nobody can say it is a verdict: a crash, for example.
    case 'unclear':
    case 'not-run': {
      const what = mark === 'unclear' ? 'no clear result' : 'could not run';
      const why = causeWords(result?.outcome);
      return why ? `${what}: ${why}` : what;
    }
  }
}
