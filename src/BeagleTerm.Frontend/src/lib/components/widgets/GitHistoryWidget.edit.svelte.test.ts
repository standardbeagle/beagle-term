// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL widget; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const heard = vi.hoisted(() => new Map<string, () => void>());
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: (type: string, handler: () => void) => { heard.set(type, handler); return () => {}; },
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

const HOSTS: Record<string, object> = vi.hoisted(() => ({ here: { connectionKind: 'local' }, there: { connectionKey: 'ssh:there' } }));
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { getSessionManager: (id: string) => HOSTS[id] } }));

import { mount, unmount, tick } from 'svelte';
import GitHistoryWidget from './GitHistoryWidget.svelte';
import { rowsInPieces, type Split } from './history-split';
import { HANG_MS } from '../../../test-setup/test-timeouts';

if (typeof globalThis.ResizeObserver === 'undefined') {
  globalThis.ResizeObserver = class { observe() {} unobserve() {} disconnect() {} } as unknown as typeof ResizeObserver;
}

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

/** Bounded poll: a render that never comes fails the test with what it was waiting for. */
async function waitFor(cond: () => boolean, what: string, ms = HANG_MS) {
  const end = Date.now() + ms;
  while (!cond()) {
    if (Date.now() > end) throw new Error(`timed out waiting for ${what}`);
    await tick();
    await new Promise((r) => setTimeout(r, 5));
  }
}

const [A, B, C] = ['a', 'b', 'c'].map((x) => x.repeat(40));
const applyButton = () => host!.querySelector<HTMLButtonElement>('.apply button')!;
const text = () => host!.textContent!.replace(/\s+/g, ' ');

interface Version { name: string; steps: string[][]; dropped: string[]; messages?: { hash: string; text: string }[]; answers?: Record<string, unknown>[]; uncommitted?: { path: string; into: string; parts?: number[]; diff?: string }[]; splits?: Split[] }

/** A host that keeps drafts as the real one does: an edit on an older state is refused. */
function fakeHost(commits: [string, string][] = [[A, 'Add filter'], [B, 'Sort list'], [C, 'Explain it']]) {
  const state = { version: 0, at: 0, versions: [] as Version[] };
  let release: (() => void) | null = null;
  const h = {
    state,
    calls: [] as string[],
    sent: [] as [string, Record<string, unknown>][],
    head: 'h1',
    files: 0,
    canApply: true,
    /** What Apply and going back answer instead of doing it. */
    refuse: null as string | null,
    message: undefined as string | undefined,
    unfinished: null as Record<string, unknown> | null,
    /** The other branches on the commits, and which of them stay although they were to move. */
    stack: null as Record<string, unknown>[] | null,
    notMoved: [] as string[],
    earlier: commits,
    /** A conflict in the second commit, until the draft has an answer to it. */
    question: null as Record<string, unknown> | null,
    canRemember: false,
    /** The answer the host remembers to it. */
    kept: null as Record<string, unknown> | null,
    /** What an agent proposes, on the base it names. */
    proposal: null as (Version & { onto: string; answers?: Record<string, unknown>[] }) | null,
    /** The branch on the remote, as the last fetch left it. */
    copy: null as Record<string, unknown> | null,
    /** What is not committed. */
    open: [] as { status: string; path: string; problem?: string; all?: boolean }[],
    failNext: false,
    /** What each commit changes. */
    canPutParts: false,
    changes: { files: [
      { path: 'src/a.ts', status: 'M', parts: [{ line: 3, removed: 1, added: 1, text: '-old\n+new\n' }, { line: 9, removed: 0, added: 1, text: '+more\n' }] },
      { path: 'logo.png', status: 'A', binary: true, parts: [] },
    ] } as Record<string, unknown>,
    /** Hold every answer until `go`, or the answers up to the next `hold` until the function it returns. */
    hold() { h.gate = new Promise<void>((r) => { release = r; }); return release!; },
    go() { h.gate = null; release?.(); },
    gate: null as Promise<void> | null,
    save(v: Version) { state.versions = [...state.versions.slice(0, state.at), v]; state.at = state.versions.length; state.version++; },
    draft: () => ({ version: state.version, at: state.at, versions: state.versions.map((v) => v.name), gone: 0 }),
    offer(shown: boolean) {
      const p = h.proposal;
      return p && {
        current: true, shown, ...(shown ? { reasons: [{ hash: B, text: 'It fixes the first' }] } : {}),
        summary: { id: 'p1', by: 'Claude', title: p.name, onto: p.onto, commits: commits.length, becomes: p.steps.length, conflicts: false, fileCount: 0, answers: 0 },
      };
    },
    canTest: false,
    /** Holds the answers about the tests back. */
    slow: undefined as Promise<void> | undefined,
    testRun: null as Record<string, unknown> | null,
    testOthers: [] as { branch: string; command: string }[],
    testResults: [] as Record<string, unknown>[],
    /** The files after a commit are those of all up to it, whatever their order. */
    trees: (): string[] => {
      const steps = state.at ? state.versions[state.at - 1].steps : commits.map(([hash]) => [hash]);
      return steps.map((_, i) => `tree ${steps.slice(0, i + 1).flat().sort().join(' ')}`);
    },
    preview(proposal?: string): Record<string, unknown> {
      if (proposal && h.proposal) {
        const p = h.proposal;
        h.proposal = null;
        const own = { at: state.at, versions: state.versions };
        Object.assign(state, { at: 1, versions: [p] });
        const { draft: _, ...rest } = h.preview();
        Object.assign(state, own);
        h.proposal = p;
        return { ...rest, onto: p.onto, proposal: h.offer(true) };
      }
      const now: Omit<Version, 'name'> = state.at ? state.versions[state.at - 1] : { steps: commits.map(([hash]) => [hash]), dropped: [] };
      const own = now.answers?.find((a) => a.path === h.question?.path);
      const given = own?.take === 'ask' ? undefined : own ?? h.kept;
      return {
        answers: now.answers, canRemember: h.canRemember, remembered: given && given === h.kept ? 'r1' : null,
        branch: 'feature', onto: 'main', mergeBase: '0'.repeat(40), newOnBase: 1, commitCount: commits.length, files: [], fileCount: h.files,
        head: h.head, ontoHash: 'base', canApply: h.canApply, unfinished: h.unfinished, stack: h.stack,
        canSplit: true, splits: now.splits,
        rows: rowsInPieces(commits.map(([hash, subject]) => ({ hash, subject })), now.splits).map(({ hash, subject }, i) => ({
          hash, subject, message: `${subject}\n\nWhy.`, author: 'A', outcome: now.dropped.includes(hash) ? 'dropped' : 'replayed', conflictFiles: [], branches: [], onRemote: false,
          ...(i !== 1 || !h.question ? {} : given ? { answered: [{ ...given, text: null }], ...(given.take === 'below' ? { outcome: 'already-there' } : {}) }
            : { outcome: 'conflict', conflictFiles: [h.question.path], questions: [{ ...h.question, remembered: !!h.kept }] }),
        })),
        canPutParts: h.canPutParts,
        openFiles: h.open.map((f) => ({ ...now.uncommitted?.find((u) => u.path === f.path), ...f })), changedFiles: h.open.length, untrackedFiles: 0,
        uncommitted: now.uncommitted?.length ? 'texts1' : null,
        canTest: h.canTest, resultCommits: h.trees().map((tree, i) => ({ tree, from: now.steps[i] })),
        steps: now.steps, messages: now.messages, draft: h.draft(), proposal: h.offer(false), remoteCopy: state.at ? null : h.copy,
      };
    },
    async call(method: string, p: Record<string, any>) {
      h.calls.push(method);
      h.sent.push([method, p]);
      await h.gate;
      if (method === 'git:historyTestResults') {
        await h.slow;
        return { ok: true, value: { run: h.testRun, others: h.testOthers, results: h.testResults.filter((r) => r.command === p.command && p.trees.includes(r.tree)) } };
      }
      if (method === 'git:historyTest') {
        if (h.testRun && h.testRun.phase !== 'done') return { ok: true, value: { started: false, run: h.testRun } };
        h.testRun = { command: p.command, first: p.first, phase: 'running', total: 3, finished: 0, tree: h.trees()[0] };
        return { ok: true, value: { started: true, run: h.testRun } };
      }
      if (method === 'git:historyTestStop') {
        if (h.testOthers.some((o) => o.branch === p.branch)) {
          h.testOthers = h.testOthers.filter((o) => o.branch !== p.branch);
          return { ok: true, value: { stopped: true } };
        }
        h.testRun = { ...h.testRun, phase: 'done', problem: 'stopped', tree: null };
        return { ok: true, value: { stopped: true } };
      }
      if (h.failNext) { h.failNext = false; return { ok: false, error: { code: 'x', message: 'Git command failed' } }; }
      if (method === 'git:historyPreview') return { ok: true, value: h.preview(p.proposal) };
      if (method === 'git:historyChanges') return { ok: true, value: h.changes };
      if (method === 'git:fetch') return { ok: true, value: { success: true } };
      if (method === 'git:historyPush') {
        if (h.refuse) return { ok: true, value: { name: p.name, refusal: h.refuse, message: h.message } };
        h.copy = null;
        return { ok: true, value: { name: p.name } };
      }
      if (method === 'git:historySettle') {
        const offered = h.proposal;
        h.proposal = null;
        if (offered && p.take) h.save({ ...offered, name: `Proposal: ${offered.name}` });
        return { ok: true, value: { accepted: !!offered, draft: h.draft() } };
      }
      if (method === 'git:historyApply' || method === 'git:historyGoBack') {
        if (h.refuse) return { ok: true, value: { refusal: h.refuse, message: h.message, branch: 'feature' } };
        const before = h.head;
        h.head = method === 'git:historyApply' ? 'h2' : 'h1';
        const commitsBefore = commits.length;
        if (method === 'git:historyApply') {
          h.earlier = commits;
          commits = state.versions[state.at - 1].steps.map(([hash]) => [hash, 'Applied']);
          Object.assign(state, { version: state.version + 1, at: 0, versions: [] });
        } else commits = h.earlier;
        return { ok: true, value: { branch: 'feature', before, after: h.head, restorePoint: `refs/${before}`, commitsBefore, commitsAfter: commits.length,
          stack: p.stack.map((b: { name: string }) => ({ name: b.name, after: 'n1' })), notMoved: h.notMoved } };
      }
      const accepted = p.version === state.version;
      if (accepted && method === 'git:historyEdit') h.save({ name: p.name, steps: p.steps, dropped: p.dropped, messages: p.messages, answers: p.answers, uncommitted: p.uncommitted, splits: p.splits });
      else if (accepted) { state.at = p.at; state.version++; }
      return { ok: true, value: { accepted, draft: h.draft() } };
    },
  };
  return h;
}

function render(h: ReturnType<typeof fakeHost>, target?: { sessionManagerId: string; repoPath: string }) {
  host = document.createElement('div');
  document.body.appendChild(host);
  const props = $state({ data: h.preview() as Record<string, unknown>, client: { call: h.call, target }, connected: true, onData: (d: Record<string, unknown>) => { props.data = d; } });
  mounted = mount(GitHistoryWidget as never, { target: host, props }) as Record<string, unknown>;
  return props;
}

const after = () => [...host!.querySelectorAll<HTMLElement>('[data-side=after]')];
const subjects = () => after().map((r) => r.querySelector('.subject')!.textContent);
const settled = async () => {
  // The edit itself has to be on the page before its result can be waited for.
  await tick();
  await waitFor(() => !host!.textContent!.toLowerCase().includes('working it out'), 'the result');
};
const button = (name: string) => [...host!.querySelectorAll('button')].find((b) => b.textContent!.trim() === name)!;
const press = (key: string, extra: KeyboardEventInit = {}) =>
  document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true, ...extra }));

describe('tests of each commit in GitHistoryWidget', () => {
  const field = (label: string) => host!.querySelector<HTMLInputElement>(`.test #${[...host!.querySelectorAll<HTMLLabelElement>('.test label')].find((l) => l.textContent === label)!.htmlFor}`)!;
  const type = async (label: string, text: string) => {
    field(label).value = text;
    field(label).dispatchEvent(new Event('input', { bubbles: true }));
    await tick();
  };
  const marks = () => after().map((r) => r.querySelector('.mark')?.textContent ?? null);
  const say = () => host!.querySelector('.test [role=status]')!.textContent;
  const submit = () => host!.querySelector<HTMLButtonElement>('.test [type=submit]')!;
  const result = (tree: string, outcome: string, cause: string, tail = '') => ({ command: 'npm test', tree, outcome, cause, tail, at: '2026-12-27T20:00:00Z' });

  it('runs the command on exactly the result on screen, and marks each commit', async () => {
    localStorage.clear();
    const h = fakeHost();
    h.canTest = true;
    render(h);
    expect(submit().disabled).toBe(true);
    await type('Command', ' npm test ');
    await type('Run once first', 'npm ci');
    submit().click();
    await waitFor(() => say()!.includes('Testing commit 1 of 3'), 'the run');
    expect(h.sent.find(([m]) => m === 'git:historyTest')![1]).toEqual({ command: 'npm test', first: 'npm ci', head: 'h1', ontoHash: 'base', version: 0, onto: 'main', again: false });
    expect(marks()).toEqual(['not tested', 'not tested', 'testing…']);

    const [one, two, three] = h.trees();
    h.testResults = [result(one, 'passed', ''), result(two, 'failed-verdict', 'exit-1', 'expected 1, was 2'), result(three, 'infra-failed', 'tool-missing')];
    h.testRun = { ...h.testRun, phase: 'done', finished: 3, tree: null };
    await waitFor(() => marks()[2] === 'passed', 'the results');
    expect(marks()).toEqual(['could not run: program not found', 'failed', 'passed']);
    // Only said: the button stays.
    expect(host!.querySelector('.apply .tested')!.textContent).toBe('1 of 3 commits fails, 1 without a clear result.');
    expect(submit().textContent).toBe('Test the rest');
    after()[1].click();
    await tick();
    expect(host!.querySelector('.detail')!.textContent).toContain('expected 1, was 2');

    // What passed or failed with that says nothing of another command.
    await type('Command', 'npm run lint');
    expect(marks()).toEqual([null, null, null]);
    expect(host!.querySelector('.apply .tested')).toBeNull();
    await type('Command', 'npm test');
    expect(marks()[2]).toBe('passed');
  });

  it('shows the end of a run also when each answer takes longer than the time between two questions', async () => {
    vi.useFakeTimers();
    try {
      localStorage.clear();
      const h = fakeHost();
      h.canTest = true;
      render(h);
      await type('Command', 'npm test');
      submit().click();
      await vi.advanceTimersByTimeAsync(100);
      h.testResults = h.trees().map((tree) => result(tree, 'passed', ''));
      h.testRun = { ...h.testRun, phase: 'done', finished: 3, tree: null };
      Object.defineProperty(h, 'slow', { get: () => new Promise<void>((r) => setTimeout(r, 1500)) });
      await vi.advanceTimersByTimeAsync(5000);
      expect(marks()).toEqual(['passed', 'passed', 'passed']);
    } finally { vi.useRealTimers(); }
  });

  it('shows a run from another window, and says that its own was not started', async () => {
    localStorage.clear();
    const h = fakeHost();
    h.canTest = true;
    render(h);
    await type('Command', 'npm run lint');
    h.testRun = { command: 'npm test', phase: 'running', total: 3, finished: 1, tree: h.trees()[1] };
    submit().click();
    await waitFor(() => !!host!.querySelector('.test [role=alert]'), 'the refusal');
    expect(host!.querySelector('.test [role=alert]')!.textContent).toContain('yours was not started');
    expect(say()).toContain('Testing commit 2 of 3 with “npm test”');

    await unmount(mounted!);
    host!.remove();
    render(h);
    await waitFor(() => marks()[1] === 'testing…', 'the run');
    expect(field('Command').value).toBe('npm test');
  });

  it('says that a crash has no clear result', async () => {
    localStorage.setItem('beagle.history-test.v1', JSON.stringify([['local /repo', { command: 'npm test', first: '' }]]));
    const h = fakeHost();
    h.canTest = true;
    h.testResults = h.trees().map((tree) => result(tree, 'unknown', 'signal-11'));
    render(h, { sessionManagerId: 'here', repoPath: '/repo' });
    await waitFor(() => marks()[0] !== null, 'the results');
    expect(marks()[0]).toBe('no clear result: signal 11');
    expect(host!.querySelector('.apply .tested')!.textContent).toBe('No clear result for 3 commits.');
  });

  it('keeps the marks of commits with the same files after an edit, and knows the command the next time', async () => {
    localStorage.setItem('beagle.history-test.v1', JSON.stringify([['local /repo', { command: 'npm test', first: '' }], ['ssh:there /repo', { command: 'make', first: '' }]]));
    const h = fakeHost();
    h.canTest = true;
    h.testResults = h.trees().map((tree) => result(tree, 'passed', ''));
    render(h, { sessionManagerId: 'here', repoPath: '/repo' });
    await waitFor(() => marks().every((m) => m === 'passed'), 'the results from before');
    expect(field('Command').value).toBe('npm test');
    expect(host!.querySelector('.apply .tested')!.textContent).toBe('All 3 commits pass.');
    expect(submit().textContent).toBe('Test again');

    // The newest one below the one before it: only the files in the middle are new.
    after()[0].focus();
    press('j', { altKey: true, code: 'KeyJ' });
    await settled();
    await waitFor(() => marks().includes('not tested'), 'the new files');
    expect(marks()).toEqual(['passed', 'not tested', 'passed']);
    expect(submit().textContent).toBe('Test the rest');
  });

  it('stops, and says so', async () => {
    localStorage.clear();
    const h = fakeHost();
    h.canTest = true;
    render(h);
    await type('Command', 'npm test');
    submit().click();
    await waitFor(() => !!button('Stop'), 'the run');
    await waitFor(() => !button('Stop').disabled, 'Stop');
    button('Stop').click();
    await waitFor(() => say()!.startsWith('Stopped.'), 'the end');
    expect(host!.querySelector<HTMLDetailsElement>('.test')!.open).toBe(true);
    expect(marks()).toEqual([null, null, null]);
  });

  it('lets the user stop a run that the section for tests does not show', async () => {
    localStorage.clear();
    const h = fakeHost();
    h.canTest = true;
    // As with an open conflict: the draft has no commits to test.
    h.trees = () => [];
    const run = { command: 'make check', phase: 'running', total: 3, finished: 1, tree: null };
    h.testRun = run;
    h.testOthers = [{ branch: 'left', command: 'make old' }];
    render(h);
    const lines = () => [...host!.querySelectorAll<HTMLElement>('.run')].filter((l) => l.querySelector('code'));
    await waitFor(() => lines().length === 2, 'both runs');
    expect(host!.querySelector('.test')).toBeNull();
    expect(lines().map((l) => l.querySelector('code')!.textContent)).toEqual(['make check', 'make old']);

    lines()[1].querySelector('button')!.click();
    await waitFor(() => lines().length === 1, 'the end of the other');
    expect(h.sent.filter(([m]) => m === 'git:historyTestStop').map(([, p]) => p)).toEqual([{ branch: 'left' }]);
    lines()[0].querySelector('button')!.click();
    await waitFor(() => lines().length === 0, 'the end of this one');
    expect(h.sent.filter(([m]) => m === 'git:historyTestStop').at(-1)![1]).toEqual({ branch: 'feature' });
  });

  it('is not there with an older session server', () => {
    render(fakeHost());
    expect(host!.querySelector('.test')).toBeNull();
  });
});

describe('changed files in GitHistoryWidget', () => {
  const list = () => host!.querySelector('.open-files')!.textContent!.replace(/\s+/g, ' ');

  it('puts one into the commit the keys are on, applies exactly that text, and takes it out again', async () => {
    const h = fakeHost();
    h.open = [{ status: 'M', path: 'src/a.ts' }, { status: '?', path: 'new.ts' }, { status: 'M', path: 'half.ts', problem: 'staged-in-part' }];
    render(h);
    expect(list()).toContain('Choose a commit');
    after()[2].focus();
    press('u');
    await tick(); await tick();
    expect(document.activeElement!.getAttribute('aria-label')).toBe('Put src/a.ts into Add filter');
    (document.activeElement as HTMLElement).click();
    await settled();
    expect(h.state.versions.at(-1)).toMatchObject({ name: 'Put a.ts into “Add filter”', uncommitted: [{ path: 'src/a.ts', into: A }] });
    expect(list()).toContain('goes into “Add filter”');
    expect(list()).toContain('staged in part');
    expect((document.activeElement as HTMLElement).dataset.hash).toBe(A);
    expect(host!.querySelector('.apply')!.textContent).toContain('1 changed file becomes part of your commits');

    press('d');
    await settled();
    expect(list()).toContain('stays uncommitted, because its commit is dropped');
    expect(h.state.versions.at(-1)!.uncommitted).toEqual([{ path: 'src/a.ts', into: A }]);
    button('Undo').click();
    await settled();
    applyButton().click();
    await waitFor(() => h.sent.some(([m]) => m === 'git:historyApply'), 'Apply');
    expect(h.sent.find(([m]) => m === 'git:historyApply')![1]).toMatchObject({ uncommitted: 'texts1' });
  });

  it('puts only the chosen changes of a file into the commit', async () => {
    const h = fakeHost();
    const part = (line: number) => ({ line, removed: 1, added: 1, text: `-old ${line}\n+new ${line}\n` });
    const texts = { files: [{ path: 'a.ts', status: 'M', parts: [part(3), part(15), part(40)] }], diff: 't1..t2' };
    Object.assign(h, { canPutParts: true, changes: texts, open: [{ status: 'M', path: 'a.ts' }, { status: '?', path: 'new.ts' }] });
    const props = render(h);
    const box = (line: number) => host!.querySelector<HTMLInputElement>(`[aria-label="a.ts, line ${line}"]`)!;
    const choose = () => host!.querySelector<HTMLButtonElement>('[aria-label="Choose changes of a.ts"]')!;
    const put = () => button('Put chosen changes into this commit');
    const open = async () => {
      choose().click();
      await waitFor(() => !!box(3), 'the changes');
    };
    expect(host!.querySelector('[aria-label="Choose changes of new.ts"]')).toBeNull();

    await open();
    box(15).click(); box(3).click();
    await tick();
    expect(list()).toContain('2 of 3 changes chosen. Choose a commit for them.');
    expect(put().disabled).toBe(true);
    after()[2].click();
    await tick();
    expect(list()).toContain('They go into “Add filter”; the rest stays uncommitted.');
    put().click();
    await settled();
    expect(h.state.versions.at(-1)).toMatchObject({ name: 'Put 2 changes of a.ts into “Add filter”', uncommitted: [{ path: 'a.ts', into: A, parts: [0, 1], diff: 't1..t2' }] });
    expect(list()).toContain('2 changes go into “Add filter”, the rest stays uncommitted');
    expect(host!.querySelector('.apply')!.textContent).toContain('The chosen changes of 1 file become part of your commits.');

    // What was chosen is chosen again, and Escape changes nothing.
    await open();
    await waitFor(() => box(3).checked && box(15).checked && !box(40).checked, 'the earlier choice');
    box(40).dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await tick();
    expect(box(3)).toBeNull();
    expect(document.activeElement).toBe(choose());

    h.open = [{ status: 'M', path: 'a.ts', problem: 'saved-again' }];
    props.data = h.preview();
    await tick();
    expect(list()).toContain('None of it goes in until you choose again.');
    expect(host!.querySelector('.apply')!.textContent).not.toContain('chosen changes');

    // All of them, but only of the text that was read.
    h.changes = { ...texts, diff: 't1..t3' };
    await open();
    expect(box(3).checked).toBe(false);
    for (const line of [3, 15, 40]) box(line).click();
    await tick();
    put().click();
    await settled();
    expect(h.state.versions.at(-1)!.uncommitted).toEqual([{ path: 'a.ts', into: A, parts: [0, 1, 2], diff: 't1..t3' }]);
    h.open = [{ status: 'M', path: 'a.ts', all: true }];
    props.data = h.preview();
    await tick();
    expect(list()).toContain('goes into “Add filter”');
    expect(list()).not.toContain('the rest stays');
  });

  it('offers no single changes on a host that would take the whole file', () => {
    const h = fakeHost();
    h.open = [{ status: 'M', path: 'a.ts' }];
    render(h);
    expect(host!.querySelector('[aria-label="Choose changes of a.ts"]')).toBeNull();
  });

  it('goes to a file that is in no commit yet', async () => {
    const h = fakeHost();
    h.open = [{ status: 'M', path: 'a.ts' }, { status: 'M', path: 'b.ts' }];
    h.save({ name: 'x', steps: [[A], [B], [C]], dropped: [], uncommitted: [{ path: 'a.ts', into: B }] });
    render(h);
    after()[2].focus();
    press('u');
    await tick(); await tick();
    expect(document.activeElement!.getAttribute('aria-label')).toBe('Put b.ts into Add filter');
  });

  it('leaves one uncommitted again', async () => {
    const h = fakeHost();
    h.open = [{ status: 'M', path: 'a.ts' }];
    h.save({ name: 'x', steps: [[A], [B], [C]], dropped: [], uncommitted: [{ path: 'a.ts', into: B }] });
    render(h);
    button('Leave uncommitted').click();
    await settled();
    expect(h.state.versions.at(-1)).toMatchObject({ name: 'Left a.ts uncommitted', uncommitted: [] });
  });

  it('says what to do about a commit that was left at the end of the branch', () => {
    const h = fakeHost();
    h.unfinished = { branch: 'feature', restorePoint: '', fileCount: 0, files: [], stashName: '', stack: [], onTop: 'f'.repeat(40) };
    render(h);
    expect(host!.querySelector('.unfinished')!.textContent).toContain('git reset --soft HEAD~1');
  });
});

describe('splitting a commit in GitHistoryWidget', () => {
  const panel = () => host!.querySelector<HTMLElement>('.split');
  const box = (name: string) => [...panel()!.querySelectorAll<HTMLInputElement>('input[type=checkbox]')]
    .find((b) => (b.getAttribute('aria-label') ?? b.closest('label')!.textContent!.trim()) === name)!;
  async function open(h: ReturnType<typeof fakeHost>, row = 1) {
    const props = render(h);
    after()[row].focus();
    press('x');
    await waitFor(() => !!panel()?.querySelector('ul'), 'the changes');
    return props;
  }

  it('makes a commit of what was chosen, shows it at once, and moves the part into another commit', async () => {
    const h = fakeHost();
    await open(h);
    expect(h.sent.at(-1)).toEqual(['git:historyChanges', { hash: B }]);
    expect(document.activeElement).toBe(panel());
    expect(panel()!.textContent).toContain('added, not text: only as a whole');
    expect(button('Split').disabled).toBe(true);
    box('src/a.ts, line 9').click();
    await tick();
    expect(box('src/a.ts').indeterminate).toBe(true);
    const message = panel()!.querySelector('textarea')!;
    message.value = 'More of it';
    message.dispatchEvent(new Event('input', { bubbles: true }));
    h.hold();
    message.focus();
    press('Enter', { ctrlKey: true });
    await tick(); await tick();
    expect(subjects()).toEqual(['Explain it', 'Sort list', 'More of it', 'Add filter']);
    expect(panel()).toBeNull();
    expect((document.activeElement as HTMLElement).dataset.hash).toBe(`${B}/1`);
    h.go();
    await settled();
    expect(h.state.versions.at(-1)).toMatchObject({
      name: 'Split “Sort list”', steps: [[A], [`${B}/1`], [`${B}/2`], [C]], messages: [{ hash: `${B}/1`, text: 'More of it' }],
      splits: [{ hash: B, pieces: [[{ path: 'src/a.ts', parts: [1] }]] }],
    });
    expect(host!.querySelector('h3')!.textContent).toBe('3 commits become 4 on top of main, 1 with a new message');
    expect(after()[2].textContent).toContain('part 1 of 2');

    press('f');
    await settled();
    expect(subjects()).toEqual(['Explain it', 'Sort list', 'Add filter']);
    expect(host!.querySelector('h3')!.textContent).toBe('3 commits with changes moved between them on top of main');
    press('b');
    await tick();
    expect(host!.querySelectorAll('[data-side=before]')).toHaveLength(3);
    window.dispatchEvent(new KeyboardEvent('keyup', { key: 'b' }));
    await tick();
    button('As it is now').click();
    await settled();
    expect(host!.querySelectorAll('[data-side=before]')).toHaveLength(0);
  });

  it('moves a change into the commit chosen for it, as one step', async () => {
    const h = fakeHost();
    render(h);
    after()[1].focus();
    press('m');
    await waitFor(() => !!panel()?.querySelector('ul'), 'the changes');
    const move = () => button('Move to another commit…');
    expect(move().disabled).toBe(true);
    box('src/a.ts, line 9').click();
    await tick();
    const message = panel()!.querySelector('textarea')!;
    message.focus();
    press('m');
    await tick();
    expect(panel()!.closest('[hidden]')).toBeNull();
    message.value = 'Mine';
    message.dispatchEvent(new Event('input', { bubbles: true }));
    await tick();
    expect([move().disabled, button('Split').disabled]).toEqual([true, false]);
    expect(panel()!.textContent).toContain('clear it to move them');
    message.value = '';
    message.dispatchEvent(new Event('input', { bubbles: true }));
    await tick();
    const asked = () => host!.textContent!.includes('Move 1 change from “Sort list” into which commit?');
    box('src/a.ts, line 9').focus();
    press('m');
    await tick(); await tick();
    expect(asked()).toBe(true);
    expect(panel()!.closest('[hidden]')).not.toBeNull();
    expect((document.activeElement as HTMLElement).dataset.hash).toBe(B);

    // Not into itself, and nothing else can be done to a commit now.
    press('Enter');
    press('d');
    press('r');
    await tick();
    expect(asked()).toBe(true);
    press('Escape');
    await tick(); await tick();
    expect(document.activeElement).toBe(panel());
    expect(box('src/a.ts, line 9').checked).toBe(true);

    move().click();
    await tick(); await tick();
    const saved = h.state.versions.length;
    press('j');
    await tick();
    press('Enter');
    await settled();
    expect(panel()).toBeNull();
    expect(h.state.versions).toHaveLength(saved + 1);
    expect(h.state.versions.at(-1)).toMatchObject({
      name: 'Moved 1 change from “Sort list” into “Add filter”', steps: [[A, `${B}/1`], [`${B}/2`], [C]],
      splits: [{ hash: B, pieces: [[{ path: 'src/a.ts', parts: [1] }]] }],
    });
    expect((document.activeElement as HTMLElement).dataset.hash).toBe(A);
    button('Undo').click();
    await settled();
    expect(subjects()).toEqual(['Explain it', 'Sort list', 'Add filter']);
    expect(host!.textContent).not.toContain('into which commit?');
  });

  it('keeps what was chosen while the branch is looked at, another commit is asked for, or the view is away', async () => {
    const h = fakeHost();
    const props = await open(h);
    box('src/a.ts, line 9').click();
    const message = panel()!.querySelector('textarea')!;
    message.value = 'More of it';
    message.dispatchEvent(new Event('input', { bubbles: true }));
    const kept = () => [box('src/a.ts, line 9').checked, panel()!.querySelector('textarea')!.value];
    after()[0].focus();
    press('b');
    await tick();
    expect(panel()!.closest('[hidden]')).not.toBeNull();
    window.dispatchEvent(new KeyboardEvent('keyup', { key: 'b' }));
    await tick();
    expect(panel()!.closest('[hidden]')).toBeNull();
    expect(kept()).toEqual([true, 'More of it']);
    after()[2].focus();
    press('x');
    await tick(); await tick();
    expect(document.activeElement).toBe(panel());
    expect(panel()!.textContent).toContain('Split “Sort list”');
    props.data = { refusal: 'in-progress', branch: 'feature', draft: h.draft(), rows: [] };
    await tick();
    expect(panel()).toBeNull();
    props.data = h.preview();
    await waitFor(() => !!panel()?.querySelector('ul'), 'the changes again');
    expect(kept()).toEqual([true, 'More of it']);
  });

  it('does not save a message to what has the same name after Undo', async () => {
    const h = fakeHost();
    h.save({ name: 'x', steps: [[A], [`${B}/1`], [`${B}/2`], [C]], dropped: [], splits: [{ hash: B, pieces: [[{ path: 'src/a.ts' }]] }] });
    h.save({ name: 'y', steps: [[A], [`${B}/1`], [`${B}/2`], [`${B}/3`], [C]], dropped: [], splits: [{ hash: B, pieces: [[{ path: 'src/a.ts', parts: [0] }], [{ path: 'src/a.ts', parts: [1] }]] }] });
    render(h);
    after()[2].focus();
    press('r');
    await waitFor(() => !!host!.querySelector('form.detail'), 'the message');
    button('Undo').click();
    await settled();
    expect(host!.querySelector('form.detail')).toBeNull();
    button('Redo').click();
    await settled();
    expect(host!.querySelector('form.detail')).not.toBeNull();
  });

  it('shows only what is in the piece, and leaves something in both', async () => {
    const h = fakeHost();
    h.save({ name: 'x', steps: [[A], [`${B}/1`], [`${B}/2`], [C]], dropped: [], splits: [{ hash: B, pieces: [[{ path: 'src/a.ts' }]] }] });
    await open(h, 2);
    expect(panel()!.textContent).not.toContain('logo.png');
    box('src/a.ts').click();
    await tick();
    expect(panel()!.textContent).toContain('Leave at least one change');
    expect(button('Split').disabled).toBe(true);
    box('src/a.ts, line 3').click();
    await tick();
    button('Split').click();
    await settled();
    expect(h.state.versions.at(-1)!.splits).toEqual([{ hash: B, pieces: [[{ path: 'src/a.ts', parts: [1] }], [{ path: 'src/a.ts', parts: [0] }]] }]);
    after()[1].focus();
    press('x');
    await waitFor(() => !!panel()?.textContent!.includes('only one change'), 'the last piece');
    press('Escape');
    await tick();
    expect(panel()).toBeNull();
  });

  it('says why when the host cannot list the changes, or cannot split like that', async () => {
    const h = fakeHost();
    h.changes = { refusal: 'cannot-split', files: [] };
    const props = render(h);
    after()[1].focus();
    press('x');
    await waitFor(() => !!panel()?.textContent!.includes('cannot be split here'), 'the reason');
    h.save({ name: 'x', steps: [[A], [B], [C]], dropped: [] });
    props.data = { refusal: 'cannot-split', branch: 'feature', draft: h.draft(), rows: [] };
    await tick();
    expect(text()).toContain('cannot be split like this');
    button('Undo').click();
    await settled();
    expect(h.state.at).toBe(0);
    expect(subjects()).toHaveLength(3);
  });

  it('is not offered by a host that cannot do it', async () => {
    const h = fakeHost();
    const props = render(h);
    props.data = { ...h.preview(), canSplit: undefined };
    await tick();
    after()[1].click();
    await tick();
    expect(button('Split…')).toBeUndefined();
    after()[1].focus();
    press('x');
    await tick();
    expect(panel()).toBeNull();
  });
});

describe('editing in GitHistoryWidget', () => {
  it('moves, folds and drops from the keyboard, and stays on the commit', async () => {
    const h = fakeHost();
    render(h);
    after()[0].focus();
    press('j', { altKey: true, code: 'KeyJ' });
    await tick(); await tick();
    expect(subjects()).toEqual(['Sort list', 'Explain it', 'Add filter']);
    expect((document.activeElement as HTMLElement).dataset.hash).toBe(C);
    press('f');
    await tick(); await tick();
    expect(subjects()).toEqual(['Sort list', 'Add filter']);
    expect((document.activeElement as HTMLElement).dataset.hash).toBe(A);
    press('k');
    await tick(); await tick();
    press('d');
    await settled();
    expect(subjects()).toEqual(['Add filter']);
    expect(host!.querySelector('h3')!.textContent).toBe('3 commits become 1 on top of main');
    expect(h.state.versions.at(-1)).toMatchObject({ steps: [[A, C]], dropped: [B] });
    expect(h.state.versions.map((v) => v.name)).toEqual(['Moved “Explain it” down', 'Folded “Explain it” into “Add filter”', 'Dropped “Sort list”']);
  });

  it('shows an edit before the host answers, and asks for one result for several edits', async () => {
    const h = fakeHost();
    render(h);
    h.hold();
    after()[0].focus();
    press('j', { altKey: true, code: 'KeyJ' });
    await tick(); await tick();
    press('j', { altKey: true, code: 'KeyJ' });
    await tick(); await tick();
    expect(subjects()).toEqual(['Sort list', 'Add filter', 'Explain it']);
    expect(after()[0].textContent).toContain('working it out');
    h.go();
    await settled();
    expect(h.calls).toEqual(['git:historyEdit', 'git:historyEdit', 'git:historyPreview']);
    expect(after()[0].textContent).toContain('no conflict');
  });

  it('goes back and forward, and to any version, without losing what was undone', async () => {
    const h = fakeHost();
    render(h);
    after()[2].click();
    await tick();
    button('Drop').click();
    await settled();
    expect(subjects()).toEqual(['Explain it', 'Sort list']);
    after()[0].focus();
    press('z', { ctrlKey: true });
    await settled();
    expect(subjects()).toHaveLength(3);
    press('Z', { ctrlKey: true, shiftKey: true });
    await settled();
    expect(subjects()).toHaveLength(2);
    button('As it is now').click();
    await settled();
    expect(subjects()).toHaveLength(3);
    expect(button('Redo').disabled).toBe(false);
  });

  it('shows the branch as it is now only once it differs, or when asked', async () => {
    const before = () => host!.querySelectorAll('[data-side=before]').length;
    const h = fakeHost();
    render(h);
    expect(before()).toBe(0);
    expect(after()[0].querySelector('code')!.textContent).toBe(C.slice(0, 7));
    after()[0].focus();
    press('d');
    await settled();
    expect(before()).toBe(3);

    // Back to the same list: the keys go on in the one that stays.
    host!.querySelector<HTMLElement>(`[data-side=before][data-hash="${B}"]`)!.focus();
    press('z', { ctrlKey: true });
    await waitFor(() => before() === 0, 'one list');
    await waitFor(() => (document.activeElement as HTMLElement).dataset.side === 'after', 'the focus');

    press('B', { shiftKey: true });
    await tick();
    expect(before()).toBe(3);
    // The button that was used is gone; the other one has the focus, and the keys go on.
    button('Hide').focus();
    button('Hide').click();
    await waitFor(() => document.activeElement === button('Compare with your branch now'), 'the focus');
    button('Compare with your branch now').click();
    await waitFor(() => document.activeElement === button('Hide'), 'the focus back');
    press('B', { shiftKey: true });
    await waitFor(() => before() === 0, 'the key');

    after()[0].focus();
    press('d');
    await settled();
    // Hidden on purpose, so it stays so, and says what is missing.
    expect(before()).toBe(0);
    expect(host!.querySelector('.head')!.textContent).toContain('1 commit left out');

    // Finding that commit shows it where it still is.
    press('/');
    await waitFor(() => !!host!.querySelector('.list input'), 'the search');
    const input = host!.querySelector<HTMLInputElement>('.list input')!;
    input.value = C.slice(0, 7);
    input.dispatchEvent(new Event('input', { bubbles: true }));
    await waitFor(() => before() === 3, 'the dropped commit');
  });

  it('says that commits are left out while the list with them is hidden', async () => {
    const h = fakeHost();
    h.save({ name: 'x', steps: [[C], [A]], dropped: [B] });
    h.proposal = { name: 'Less', steps: [[A]], dropped: [B, C], onto: 'main' };
    render(h);
    expect(host!.querySelectorAll('[data-side=before]')).toHaveLength(3);
    button('Hide').click();
    await tick();
    expect(host!.querySelector('.head')!.textContent).toContain('1 commit left out');
    // Another list, so the choice is open again.
    button('Look at it').click();
    await waitFor(() => host!.querySelectorAll('[data-side=before]').length === 3, 'both lists');
  });

  it('puts a dropped commit back from the left side', async () => {
    const h = fakeHost();
    h.save({ name: 'x', steps: [[C], [A]], dropped: [B] });
    render(h);
    host!.querySelector<HTMLElement>(`[data-side=before][data-hash="${B}"]`)!.click();
    await tick();
    button('Put back').click();
    await settled();
    expect(subjects()).toEqual(['Sort list', 'Add filter', 'Explain it']);
  });

  it('shows the other window\'s draft when that was first, and puts mine on it only when asked', async () => {
    const h = fakeHost();
    render(h);
    h.save({ name: 'theirs', steps: [[A], [B]], dropped: [C] });
    after()[0].focus();
    press('j', { altKey: true, code: 'KeyJ' });
    await waitFor(() => host!.textContent!.includes('another window'), 'the notice');
    await settled();
    expect(subjects()).toEqual(['Sort list', 'Add filter']);
    expect(h.state.versions).toHaveLength(1);
    button('Use mine instead').click();
    await settled();
    expect(subjects()).toEqual(['Sort list', 'Explain it', 'Add filter']);
    expect(h.state.versions).toHaveLength(2);
    expect(host!.textContent).not.toContain('another window');
  });

  it('says so when an edit was not saved, and shows what the host has', async () => {
    const h = fakeHost();
    render(h);
    h.failNext = true;
    after()[0].focus();
    press('d');
    await waitFor(() => !!host!.querySelector('[role=alert]'), 'the error');
    await settled();
    expect(host!.textContent).toContain('Git command failed');
    expect(subjects()).toHaveLength(3);
  });

  const textarea = () => host!.querySelector('textarea');
  const type = (text: string) => { textarea()!.value = text; textarea()!.dispatchEvent(new Event('input', { bubbles: true })); };

  it('writes a new message, and leaves the letters to its text field', async () => {
    const h = fakeHost();
    render(h);
    after()[0].focus();
    press('r');
    await tick(); await tick();
    expect(document.activeElement).toBe(textarea());
    expect(textarea()!.value).toBe('Explain it\n\nWhy.');
    press('d');
    type('Explain the filter\n\nBecause.\n');
    press('Enter', { ctrlKey: true });
    await settled();
    expect(textarea()).toBeNull();
    expect(subjects()[0]).toBe('Explain the filter');
    expect(after()[0].textContent).toContain('new message');
    expect((document.activeElement as HTMLElement).dataset.hash).toBe(C);
    expect(h.state.versions).toMatchObject([{ name: 'New message for “Explain it”', messages: [{ hash: C, text: 'Explain the filter\n\nBecause.' }] }]);
  });

  it('keeps what is being written when another commit is chosen, and drops it only on Cancel', async () => {
    const h = fakeHost();
    render(h);
    after()[0].focus();
    press('r');
    await tick(); await tick();
    type('Half a mess');
    after()[1].click();
    press('r');
    await tick(); await tick();
    expect(textarea()!.value).toBe('Half a mess');
    press('Escape');
    await tick();
    expect(textarea()).toBeNull();
    expect(h.calls).toEqual([]);
  });

  it('offers a written message again when the host did not save it', async () => {
    const h = fakeHost();
    render(h);
    after()[0].focus();
    press('r');
    await tick(); await tick();
    type('Precious');
    h.failNext = true;
    press('Enter', { ctrlKey: true });
    await waitFor(() => !!button('Try again'), 'the offer');
    await settled();
    button('Try again').click();
    await settled();
    expect(subjects()[0]).toBe('Precious');
    expect(host!.querySelector('[role=alert]')).toBeNull();
  });

  it('folds with both messages, and into any commit that is chosen', async () => {
    const h = fakeHost();
    render(h);
    after()[0].focus();
    press('s');
    await settled();
    expect(h.state.versions.at(-1)).toMatchObject({ steps: [[A], [B, C]], messages: [{ hash: B, text: 'Sort list\n\nWhy.\n\nExplain it\n\nWhy.' }] });
    press('z', { ctrlKey: true });
    await settled();

    after()[0].focus();
    press('F', { shiftKey: true });
    await tick(); await tick();
    expect(host!.textContent).toContain('into which commit?');
    press('d');
    press('Enter');
    press('Escape');
    await tick(); await tick();
    expect(host!.textContent).not.toContain('into which commit?');
    expect(subjects()).toHaveLength(3);

    press('F', { shiftKey: true });
    await tick(); await tick();
    press('j'); await tick(); await tick();
    press('j'); await tick(); await tick();
    press('Enter');
    await settled();
    expect(h.state.versions.at(-1)).toMatchObject({ name: 'Folded “Explain it” into “Add filter”', steps: [[A, C], [B]], messages: [] });
    expect((document.activeElement as HTMLElement).dataset.hash).toBe(A);
  });

  /** happy-dom lays nothing out: give each row the place the real ones have. */
  function dragRow(from: number, y: number, end: () => void) {
    after().forEach((r, i) => { r.getBoundingClientRect = () => ({ top: i * 54, height: 48 }) as DOMRect; });
    const pointer = (type: string, at: number) =>
      new PointerEvent(type, { bubbles: true, cancelable: true, button: 0, pointerId: 1, pointerType: 'mouse', clientX: 5, clientY: at });
    after()[from].dispatchEvent(pointer('pointerdown', from * 54 + 24));
    window.dispatchEvent(pointer('pointermove', y));
    end();
    return () => window.dispatchEvent(pointer('pointerup', y));
  }

  it('moves a commit by dragging it, as one edit, and not at all on Escape', async () => {
    const h = fakeHost();
    render(h);
    let release = dragRow(0, 140, () => {});
    await tick();
    expect(host!.querySelector('.drop-line')).not.toBeNull();
    release();
    await settled();
    expect(subjects()).toEqual(['Sort list', 'Add filter', 'Explain it']);
    expect(h.state.versions.map((v) => v.name)).toEqual(['Moved “Explain it”']);

    release = dragRow(2, 1, () => window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' })));
    release();
    await tick();
    expect(host!.querySelector('.drop-line')).toBeNull();
    expect(h.state.versions).toHaveLength(1);
  });

  const focused = () => (document.activeElement as HTMLElement).dataset;
  const lettered = (n: number): [string, string][] => Array.from({ length: n }, (_, i) => [(i + 10).toString(36).repeat(40), `Commit ${i + 1}`]);
  const release = (key: string) => window.dispatchEvent(new KeyboardEvent('keyup', { key }));

  it('selects several commits with Shift, and moves, folds and drops them as one edit', async () => {
    const h = fakeHost([...lettered(4)]);
    const [one, two, three, four] = lettered(4).map(([hash]) => hash);
    render(h);
    after()[1].click();
    after()[1].focus();
    press('J', { shiftKey: true });
    await tick(); await tick();
    expect(after().map((r) => r.getAttribute('aria-pressed'))).toEqual(['false', 'true', 'true', 'false']);
    expect(host!.querySelector('.detail')!.textContent).toContain('2 commits selected');
    press('k', { altKey: true, code: 'KeyK' });
    await tick(); await tick();
    expect(subjects()).toEqual(['Commit 3', 'Commit 2', 'Commit 4', 'Commit 1']);
    // Still selected together, so the next key is about both again.
    press('f');
    await tick(); await tick();
    expect(subjects()).toEqual(['Commit 4', 'Commit 1']);
    await settled();
    expect(h.state.versions.map((v) => v.name)).toEqual(['Moved 2 commits up', 'Folded 2 commits into “Commit 4”']);
    expect(h.state.versions.at(-1)!.steps).toEqual([[one], [four, two, three]]);
    press('z', { ctrlKey: true });
    await settled();
    after()[0].click();
    after()[1].dispatchEvent(new MouseEvent('click', { bubbles: true, shiftKey: true }));
    await tick();
    after()[1].focus();
    press('d');
    await settled();
    expect(subjects()).toEqual(['Commit 4', 'Commit 1']);
    expect(h.state.versions.at(-1)).toMatchObject({ name: 'Dropped 2 commits', dropped: [two, three] });
  });

  it('is about one commit again after a plain key or click', async () => {
    const h = fakeHost();
    render(h);
    after()[0].click();
    after()[0].focus();
    press('J', { shiftKey: true });
    await tick(); await tick();
    press('j');
    await tick(); await tick();
    expect(after().map((r) => r.getAttribute('aria-pressed'))).toEqual(['false', 'false', 'true']);
    press('d');
    await settled();
    expect(h.state.versions.at(-1)!.dropped).toEqual([A]);
  });

  it('shows the branch without changes while B is held, and changes nothing then', async () => {
    const h = fakeHost();
    render(h);
    after()[0].focus();
    press('j', { altKey: true, code: 'KeyJ' });
    await settled();
    expect(subjects()).toEqual(['Sort list', 'Explain it', 'Add filter']);
    press('b');
    await tick(); await tick();
    expect(subjects()).toEqual(['Explain it', 'Sort list', 'Add filter']);
    expect(host!.textContent).toContain('Your branch without changes');
    press('b', { repeat: true });
    press('d');
    await tick(); await tick();
    release('b');
    await tick(); await tick();
    expect(subjects()).toEqual(['Sort list', 'Explain it', 'Add filter']);
    expect(focused().hash).toBe(C);
    expect(h.state.versions).toHaveLength(1);
  });

  it('shows a long run of untouched commits as one line, and opens it', async () => {
    const h = fakeHost(lettered(20));
    render(h);
    // The newest eight are always there; the twelve older ones are one line on each side.
    expect(subjects()).toEqual([...Array.from({ length: 8 }, (_, i) => `Commit ${20 - i}`), '12 commits']);
    button('Compare with your branch now').click();
    await tick();
    expect(host!.querySelectorAll('[data-side=before]')).toHaveLength(9);
    after()[7].focus();
    press('j');
    await tick(); await tick();
    expect(focused().hash).toBe(lettered(20)[11][0]);
    press('d');
    await tick();
    expect(h.calls).toEqual([]);
    (document.activeElement as HTMLElement).click();
    await tick(); await tick();
    expect(after()).toHaveLength(20);
    expect(focused().hash).toBe(lettered(20)[11][0]);
  });

  it('finds a commit by its message or hash, also inside a folded line', async () => {
    const h = fakeHost(lettered(20));
    render(h);
    after()[0].focus();
    press('/');
    await tick(); await tick();
    const field = host!.querySelector<HTMLInputElement>('[aria-label="Find a commit by message or hash"]')!;
    expect(document.activeElement).toBe(field);
    const type = async (text: string) => {
      field.value = text;
      field.dispatchEvent(new Event('input', { bubbles: true }));
      await tick(); await tick();
    };
    await type('commit 1');
    expect(host!.querySelector('[role=search] [role=status]')!.textContent).toBe('1 of 11');
    press('Enter');
    await tick(); await tick();
    expect(host!.querySelector('.detail strong')!.textContent).toBe('Commit 18');
    press('Enter', { shiftKey: true });
    press('Enter', { shiftKey: true });
    await tick(); await tick();
    expect(host!.querySelector('.detail strong')!.textContent).toBe('Commit 1');
    await type(lettered(20)[4][0].slice(0, 7));
    press('Escape');
    await tick(); await tick();
    expect(field.isConnected).toBe(false);
    expect(focused()).toMatchObject({ side: 'after', hash: lettered(20)[4][0] });
    expect(subjects()).toContain('Commit 5');
  });

  it('leaves the keys to the text field', async () => {
    const h = fakeHost();
    render(h);
    host!.querySelector('input')!.focus();
    press('d');
    press('z', { ctrlKey: true });
    await tick();
    expect(h.calls.filter((c) => c !== 'git:branches')).toEqual([]);
  });
});

describe('Apply in GitHistoryWidget', () => {
  async function fold(h: ReturnType<typeof fakeHost>) {
    render(h);
    after()[0].focus();
    press('f');
    await settled();
  }

  it('applies the result on screen, starts again from the new commits, and goes back', async () => {
    const h = fakeHost();
    await fold(h);
    const version = h.state.version;
    expect(applyButton().textContent).toBe('Apply: 3 commits become 2');
    applyButton().click();
    await waitFor(() => text().includes('Applied to feature: 3 commits became 2.'), 'the outcome');
    await settled();
    expect(h.sent.find(([m]) => m === 'git:historyApply')![1]).toEqual({ head: 'h1', ontoHash: 'base', version, onto: 'main', stack: [] });
    // The saved plan was for commits that are gone: the view must not hold on to it.
    expect(subjects()).toEqual(['Applied', 'Applied']);
    expect(host!.querySelector('.versions')).toBeNull();

    button('Go back to the earlier commits').click();
    await waitFor(() => text().includes('feature is back on its earlier commits.'), 'the way back');
    expect(h.sent.find(([m]) => m === 'git:historyGoBack')![1]).toEqual({ restorePoint: 'refs/h1', head: 'h2', stack: [] });
    await settled();
    expect(subjects()).toEqual(['Explain it', 'Sort list', 'Add filter']);
    expect(button('Apply it again').disabled).toBe(false);
  });

  it('moves the other branches along that are ticked, and takes them back', async () => {
    const h = fakeHost();
    h.stack = [
      { name: 'lower', from: 'l1', at: A, elsewhere: false, moves: true, gains: 1, loses: 0 },
      { name: 'part', from: 'p1', at: null, elsewhere: false, moves: true, gains: 0, loses: 0 },
      { name: 'backup', from: 'b1', at: A, elsewhere: false, moves: false, gains: 0, loses: 0 },
      { name: 'open', from: 'o1', at: A, elsewhere: true, moves: false, gains: 0, loses: 0 },
    ];
    await fold(h);
    const box = (name: string) => [...host!.querySelectorAll('.stack label')].find((l) => l.textContent!.includes(name))!.querySelector('input')!;
    expect(text()).toContain('moves along: gets 1 commit it does not have now');
    expect(text()).toContain('moves along: nothing is left of its commits');
    expect(text()).toContain('because it is open in another worktree');
    expect([box('lower').checked, box('part').checked, box('backup').checked, box('open').checked, box('open').disabled]).toEqual([true, true, false, false, true]);
    box('part').click();
    box('backup').click();
    await tick();
    applyButton().click();
    await waitFor(() => text().includes('lower, backup moved along.'), 'the outcome');
    await settled();
    expect(h.sent.find(([m]) => m === 'git:historyApply')![1].stack).toEqual([{ name: 'lower', from: 'l1' }, { name: 'backup', from: 'b1' }]);
    button('Go back to the earlier commits').click();
    await waitFor(() => text().includes('is back on its earlier commits.'), 'the way back');
    expect(h.sent.find(([m]) => m === 'git:historyGoBack')![1].stack).toEqual([{ name: 'lower', from: 'n1' }, { name: 'backup', from: 'n1' }]);
  });

  it('goes back without a branch that has moved since, on the second press', async () => {
    const h = fakeHost();
    h.stack = [{ name: 'lower', from: 'l1', at: A, elsewhere: false, moves: true, gains: 0, loses: 0 }];
    await fold(h);
    applyButton().click();
    await waitFor(() => text().includes('lower moved along.'), 'the outcome');
    await settled();
    Object.assign(h, { refuse: 'stack-changed', message: 'lower' });
    button('Go back to the earlier commits').click();
    await waitFor(() => text().includes('Press the button again'), 'the reason');
    await settled();
    h.refuse = null;
    button('Go back to the earlier commits').click();
    await waitFor(() => text().includes('is back on its earlier commits.'), 'the way back');
    expect(h.sent.filter(([m]) => m === 'git:historyGoBack').map(([, p]) => p.stack)).toEqual([[{ name: 'lower', from: 'n1' }], []]);
  });

  it('names a branch that did not move along, and a stack that was cut off', async () => {
    const h = fakeHost();
    h.stack = [{ name: 'lower', from: 'l1', at: A, elsewhere: false, moves: true, gains: 0, loses: 0 }];
    h.notMoved = ['lower'];
    await fold(h);
    h.unfinished = { branch: 'feature', restorePoint: 'r', fileCount: 0, files: [], stashName: 's', stash: null, stack: ['lower'], branchMoved: true };
    applyButton().click();
    await waitFor(() => text().includes('These branches did not move along'), 'the warning');
    await settled();
    expect(text()).toContain('feature has its new commits, but lower did not move along and still has its earlier ones.');
    expect(text()).not.toContain('git stash push');
  });

  it('says why nothing was applied, and shows the branch as it is now', async () => {
    const h = fakeHost();
    await fold(h);
    h.refuse = 'branch-moved';
    const before = h.calls.filter((m) => m === 'git:historyPreview').length;
    applyButton().click();
    await waitFor(() => !!host!.querySelector('[role=alert]'), 'the reason');
    expect(text()).toContain('Your branch has changed since this was worked out.');
    expect(h.calls.filter((m) => m === 'git:historyPreview').length).toBe(before + 1);
  });

  it('says that git changes files, and passes on why git did not', async () => {
    const h = fakeHost();
    Object.assign(h, { files: 2, refuse: 'git-refused', message: 'error: would be overwritten by checkout: a.txt' });
    await fold(h);
    expect(text()).toContain('git changes 2 files on disk.');
    applyButton().click();
    await waitFor(() => !!host!.querySelector('[role=alert]'), 'the reason');
    expect(host!.querySelector('[role=alert]')!.textContent).toContain('nothing was changed. It said:error: would be overwritten by checkout: a.txt');
  });

  it('explains an Apply that was cut off, for as long as the host says so', async () => {
    const h = fakeHost();
    // Every click only makes the view ask again.
    h.refuse = 'branch-moved';
    h.unfinished = { branch: 'feature', restorePoint: 'refs/beagle/restore/20261226T1-ab/heads/feature', fileCount: 3, files: ['a.txt', 'b.txt'], stashName: 'beagle-1', stash: null };
    await fold(h);
    expect(text()).toContain('git was stopped while it changed files on disk.');
    expect(text()).toContain('3 files are not as feature has them: a.txt, b.txt and 1 more file.');
    expect(text()).toContain('git stash push --include-untracked -m beagle-1');
    expect(text()).not.toContain('git restore --overlay');
    h.unfinished = { ...h.unfinished, fileCount: 0, files: [], stash: 'd'.repeat(40) };
    applyButton().click();
    await waitFor(() => text().includes('git restore --overlay --source="dddddddddd^3" -- FILE'), 'the way back');
    expect(text()).not.toContain('git stash push');
    h.unfinished = null;
    applyButton().click();
    await waitFor(() => !text().includes('git was stopped'), 'the note to go');
  });

  it('does not go back over newer commits', async () => {
    const h = fakeHost();
    await fold(h);
    applyButton().click();
    await waitFor(() => !!button('Go back to the earlier commits'), 'the outcome');
    await settled();
    expect(button('Go back to the earlier commits').disabled).toBe(false);
    h.head = 'h3';
    after()[0].focus();
    press('j', { altKey: true, code: 'KeyJ' });
    await settled();
    expect(button('Go back to the earlier commits').disabled).toBe(true);
  });

  it.each([
    ['the host cannot', (h: ReturnType<typeof fakeHost>) => { h.canApply = false; }, 'session server on this host is too old'],
  ])('is off with the reason when %s', async (_what, change, why) => {
    const h = fakeHost();
    change(h);
    await fold(h);
    expect(applyButton().disabled).toBe(true);
    expect(text()).toContain(why);
  });

  it('waits for a message that is being written', async () => {
    const h = fakeHost();
    await fold(h);
    press('r');
    await waitFor(() => !!host!.querySelector('textarea'), 'the message field');
    expect(applyButton().disabled).toBe(true);
    button('Cancel').click();
    await tick();
    expect(applyButton().disabled).toBe(false);
  });
});

describe('suggested clean-up', () => {
  const D = 'd'.repeat(40);
  const messy: [string, string][] = [[A, 'Add filter'], [B, 'Sort list'], [C, 'fixup! Add filter'], [D, 'fixup! Sort list']];
  const cards = () => [...host!.querySelectorAll('.suggestions li')];

  it('changes nothing by itself, and puts one in the draft', async () => {
    const h = fakeHost(messy);
    render(h);
    expect(cards()).toHaveLength(2);
    expect(h.calls).toEqual([]);
    cards()[0].querySelector('button')!.click();
    await settled();
    expect(h.state.versions.at(-1)).toMatchObject({ name: 'Folded “fixup! Add filter” into “Add filter”', steps: [[A, C], [B], [D]] });
    expect((document.activeElement as HTMLElement).dataset.hash).toBe(A);
    expect(cards()).toHaveLength(1);
    button('Undo').click();
    await settled();
    expect(cards()).toHaveLength(2);
  });

  it('goes to the first with A, and takes all with Shift+A as one change', async () => {
    const h = fakeHost(messy);
    render(h);
    await tick();
    after()[0].focus();
    press('a');
    expect(document.activeElement).toBe(cards()[0].querySelector('button'));
    press('A', { shiftKey: true });
    await settled();
    expect(h.state.versions).toHaveLength(1);
    expect(h.state.versions[0]).toMatchObject({ name: 'Took 2 suggested folds', steps: [[A, C], [B, D]] });
    expect(host!.querySelector('.suggestions')).toBeNull();
  });

  it('waits while a message is being written', async () => {
    const h = fakeHost(messy);
    render(h);
    await tick();
    after()[3].focus();
    press('r');
    await tick();
    expect(cards()[0].querySelector('button')!.disabled).toBe(true);
    after()[0].focus();
    press('A', { shiftKey: true });
    press('s');
    await tick();
    expect(h.calls).toEqual([]);
    button('Cancel').click();
    await tick();
    expect(cards()[0].querySelector('button')!.disabled).toBe(false);
  });

  it('ends choosing a commit to fold into, and shows only the first few', async () => {
    const many = [...messy, ...['1', '2'].map((c): [string, string] => [c.repeat(40), 'fixup! Sort list'])];
    const h = fakeHost(many);
    render(h);
    await tick();
    expect(cards()).toHaveLength(3);
    button('Show all 4').click();
    await tick();
    expect(cards()).toHaveLength(4);
    after()[0].focus();
    press('F', { shiftKey: true });
    await tick();
    cards()[0].querySelector('button')!.click();
    await settled();
    press('Enter');
    await settled();
    expect(h.state.versions).toHaveLength(1);
  });
});

describe('answering a conflict', () => {
  const question = {
    path: 'src/list.ts', base: A, belowHash: B, commitHash: C, canAnswer: true,
    merged: `top\n<<<<<<< ${A}\nmain\n=======\nmine\n>>>>>>> ${B}\nend\n`,
  };
  const area = () => host!.querySelector<HTMLTextAreaElement>('.question textarea')!;
  const open = async (q: Record<string, unknown> = question) => {
    const h = fakeHost();
    h.question = q;
    render(h);
    after()[1].click();
    await waitFor(() => !!host!.querySelector('.question'), 'the question');
    return h;
  };
  const uses = () => [...host!.querySelectorAll<HTMLButtonElement>('.place button')];

  it('chooses nothing by itself, and saves once every place is settled', async () => {
    const h = await open();
    expect(host!.textContent).toContain('From your commit “Sort list”');
    expect(host!.textContent).toContain('Choose the commit to answer it');
    expect(button('Save answer').disabled).toBe(true);
    expect(h.calls).toEqual([]);
    uses()[1].click();
    await tick();
    expect(area().value).toBe('top\nmine\nend\n');
    expect(document.activeElement).toBe(area());
    button('Start again').click();
    await tick();
    expect(uses()).toHaveLength(2);
    uses()[1].click();
    await tick();
    expect(h.calls).toEqual([]);
    button('Save answer').click();
    await settled();
    expect(h.state.versions.at(-1)).toMatchObject({
      name: 'Answered: list.ts', answers: [{ path: 'src/list.ts', base: A, belowHash: B, commitHash: C, take: 'text', text: 'top\nmine\nend\n' }],
    });
    expect(after()[1].textContent).toContain('with your answer');
    expect((document.activeElement as HTMLElement).dataset.hash).toBe(B);
    expect(host!.querySelector('.question')).toBeNull();
    button('Ask again').click();
    await settled();
    expect(host!.querySelector('.question')).not.toBeNull();
  });

  it('remembers only what was ticked, and a remembered answer can be changed', async () => {
    const h = fakeHost();
    Object.assign(h, { question, canRemember: true });
    render(h);
    after()[1].click();
    await waitFor(() => !!host!.querySelector('.question'), 'the question');
    const box = () => host!.querySelector<HTMLInputElement>('.remember input')!;
    expect(box().checked).toBe(false);
    box().click();
    after()[0].click();
    await waitFor(() => !host!.querySelector('.question'), 'the other commit');
    after()[1].click();
    await waitFor(() => !!host!.querySelector('.question'), 'the question');
    expect(box().checked).toBe(true);
    box().click();
    button('Whole file from your commit').click();
    await settled();
    expect(h.state.versions.at(-1)!.answers).toMatchObject([{ take: 'commit', remember: null }]);
    button('Ask again').click();
    await settled();
    expect(h.state.versions.at(-1)!.answers).toMatchObject([{ take: 'ask' }]);
    box().click();
    button('Whole file from your commit').click();
    await settled();
    expect(h.state.versions.at(-1)!.answers).toMatchObject([{ take: 'commit', remember: true }]);
    expect(text()).toContain('Apply remembers the answer.');
    // Another window has only the draft to know the tick from.
    await unmount(mounted!);
    host!.remove();
    render(h);
    after()[1].click();
    await waitFor(() => text().includes('Apply remembers the answer.'), 'the answer');
    button('Ask again').click();
    await settled();
    expect(box().checked).toBe(true);
  });

  it('says that an answer was remembered, and Apply names it', async () => {
    const h = fakeHost();
    const { merged: _merged, canAnswer: _canAnswer, ...about } = question;
    h.refuse = 'branch-moved';
    Object.assign(h, { question, canRemember: true, kept: { ...about, take: 'commit', rememberedAt: '2026-12-12T12:00:00Z' } });
    render(h);
    after()[1].click();
    await waitFor(() => text().includes('is answered as on'), 'the remembered answer');
    expect(after()[1].textContent).toContain('answered as before');
    expect(text()).toMatch(/Answered as before ?1/);
    button('Change').click();
    await settled();
    expect(host!.querySelector<HTMLInputElement>('.remember input')!.checked).toBe(true);
    host!.querySelector<HTMLInputElement>('.remember input')!.click();
    button('Whole file from your commit').click();
    await settled();
    expect(h.state.versions.at(-1)!.answers).toMatchObject([{ take: 'commit', remember: false }]);
    expect(text()).toContain('Apply forgets the earlier answer.');
    button('Undo').click();
    button('Undo').click();
    await settled();
    applyButton().click();
    await waitFor(() => h.sent.some(([m]) => m === 'git:historyApply'), 'Apply');
    expect(h.sent.find(([m]) => m === 'git:historyApply')![1]).toMatchObject({ remembered: 'r1' });
  });

  it('can ask again about a commit that the answer left nothing of', async () => {
    await open();
    button('Whole file as already in the result').click();
    await settled();
    expect(after()).toHaveLength(2);
    expect(host!.textContent).toContain('nothing left of it after your answer, left out');
    expect(host!.textContent).not.toContain('already in main');
    await waitFor(() => (document.activeElement as HTMLElement).dataset.hash === B, 'the focus on the left');
    button('Ask again').click();
    await settled();
    expect(host!.querySelector('.question')).not.toBeNull();
  });

  it('keeps the answers through another edit', async () => {
    const h = await open();
    button('Whole file from your commit').click();
    await settled();
    after()[0].focus();
    press('j', { altKey: true, code: 'KeyJ' });
    await settled();
    expect(h.state.versions.at(-1)!.answers).toMatchObject([{ take: 'commit', text: null }]);
  });

  it('keeps what was typed while another commit is looked at', async () => {
    await open();
    area().value = 'half done';
    area().dispatchEvent(new Event('input', { bubbles: true }));
    after()[0].click();
    await waitFor(() => !host!.querySelector('.question'), 'the other commit');
    after()[1].click();
    await waitFor(() => !!host!.querySelector('.question'), 'the question');
    expect(area().value).toBe('half done');
  });

  it('undoes one choice at a time, and never what was typed', async () => {
    const h = await open();
    const undo = () => press('z', { ctrlKey: true });
    uses()[0].click();
    await tick();
    undo();
    await tick();
    expect(uses()).toHaveLength(2);
    area().value = 'a long answer';
    area().dispatchEvent(new Event('input', { bubbles: true }));
    await tick();
    button('Save answer').focus();
    undo();
    await tick();
    expect(area().value).toBe('a long answer');
    button('Start again').click();
    await tick();
    undo();
    await tick();
    expect(area().value).toBe('a long answer');
    expect(h.calls).toEqual([]);
  });

  it('offers whole sides only for a deleted file, and nothing where one file is not the whole question', async () => {
    await open({ ...question, commitHash: null, merged: null });
    expect(area()).toBeNull();
    expect(button('Delete the file, as your commit does')).toBeTruthy();
    await unmount(mounted!);
    mounted = null;
    host!.remove();
    await open({ ...question, canAnswer: false });
    expect(host!.querySelectorAll('.question button')).toHaveLength(0);
    expect(host!.textContent).toContain('cannot be answered here yet');
  });
});

describe('a proposal in GitHistoryWidget', () => {
  const line = () => host!.querySelector('.proposal')?.textContent!.replace(/\s+/g, ' ');
  const open = (onto = 'main') => {
    const h = fakeHost();
    h.save({ name: 'Mine', steps: [[B], [A], [C]], dropped: [] });
    h.proposal = { name: 'Tidy up', steps: [[A, B], [C]], dropped: [], onto };
    render(h);
    return h;
  };
  const click = async (name: string) => { button(name).click(); await settled(); };

  it('is one line beside the draft, and is looked at without changing anything', async () => {
    const h = open();
    expect(line()).toContain('Claude proposes: Tidy up 3 commits become 2. Final files: the same.');
    expect(subjects()).toEqual(['Explain it', 'Add filter', 'Sort list']);
    await click('Look at it');
    expect(subjects()).toEqual(['Explain it', 'Add filter']);
    expect(line()).toContain('Sort list: It fixes the first');
    expect(document.activeElement!.textContent).toBe('Work on from here');
    expect(button('Undo')).toBeUndefined();
    expect(applyButton().closest('[hidden]')).not.toBeNull();
    after()[0].focus();
    press('d');
    await tick();
    expect(subjects()).toEqual(['Explain it', 'Add filter']);
    await click('Back to mine');
    expect(subjects()).toEqual(['Explain it', 'Add filter', 'Sort list']);
    expect(line()).toContain('Tidy up');
    expect(h.calls).toEqual(['git:historyPreview', 'git:historyPreview']);
  });

  it('makes room when a rebase is asked for from outside, and nothing can be applied until that is here', async () => {
    const h = fakeHost();
    h.save({ name: 'Mine', steps: [[B], [A], [C]], dropped: [] });
    const props = render(h, { sessionManagerId: 'sm1', repoPath: '/repo' });
    expect(applyButton().disabled).toBe(false);
    h.proposal = { name: 'Tidy up', steps: [[A, B], [C]], dropped: [], onto: 'main' };
    props.data = { ...h.preview(), requestedOnto: 'main' };
    await tick();
    await click('Look at it');
    // `git rebase main` typed again: the same base, without the proposal.
    props.data = { ...props.data, requestedOnto: 'main', requestedProposal: null, pending: true };
    await tick();
    expect(text()).toContain('Waiting for the rebase onto main. Below is the preview from before.');
    expect(applyButton().disabled).toBe(true);
    props.data = { ...props.data, pending: 'failed' };
    await tick();
    expect(text()).toContain('Could not load the rebase onto main.');
    expect(applyButton().disabled).toBe(true);
    props.connected = false;
    await tick();
    expect(text()).toContain('Reconnect this panel to see the rebase onto main.');
    props.connected = true;
    props.data = { ...h.preview(), requestedOnto: 'main' };
    await tick(); await tick();
    expect(text()).not.toContain('Below is the preview from before');
    expect(applyButton().disabled).toBe(false);
    const before = h.calls.length;
    heard.get('git:historyProposed')!();
    await waitFor(() => h.calls.length > before, 'the refresh');
    await settled();
    expect(h.sent.at(-1)![1]).toEqual({ remembers: true, onto: 'main' });
    expect(subjects()).toEqual(['Explain it', 'Add filter', 'Sort list']);
  });

  it('goes into the draft as one version, which Undo takes back', async () => {
    const h = open();
    await click('Look at it');
    await click('Work on from here');
    expect(line()).toBeUndefined();
    expect(subjects()).toEqual(['Explain it', 'Add filter']);
    expect(h.sent.at(-1)![1]).toEqual({ remembers: true });
    await click('Undo');
    expect(subjects()).toEqual(['Explain it', 'Add filter', 'Sort list']);
  });

  it('moves to the base the proposal was made for', async () => {
    const h = open('dev');
    await click('Look at it');
    await click('Work on from here');
    expect(h.sent.at(-1)).toEqual(['git:historyPreview', { remembers: true, onto: 'dev' }]);
  });

  it('is dismissed, or says that it is gone', async () => {
    const h = open();
    await click('Dismiss');
    expect(line()).toBeUndefined();
    expect(h.state.versions.map((v) => v.name)).toEqual(['Mine']);
    h.proposal = { name: 'Again', steps: [[A, B, C]], dropped: [], onto: 'main' };
    await unmount(mounted!);
    mounted = null;
    host!.remove();
    render(h);
    await click('Look at it');
    h.proposal = null;
    await click('Work on from here');
    expect(text()).toContain('no longer there');
    expect(subjects()).toEqual(['Explain it', 'Add filter', 'Sort list']);
  });

  it('stays, or stays away, when a refresh starts before the answer is there', async () => {
    const h = fakeHost();
    h.save({ name: 'Mine', steps: [[B], [A], [C]], dropped: [] });
    h.proposal = { name: 'Tidy up', steps: [[A, B], [C]], dropped: [], onto: 'main' };
    render(h, { sessionManagerId: 'sm1', repoPath: '/repo' });
    await waitFor(() => heard.has('git:historyProposed'), 'the watch');
    for (const [name, shown] of [['Look at it', ['Explain it', 'Add filter']], ['Back to mine', ['Explain it', 'Add filter', 'Sort list']]] as const) {
      const before = h.calls.length;
      const answer = h.hold();
      button(name).click();
      await waitFor(() => h.calls.length === before + 1, 'the question');
      h.hold();
      heard.get('git:historyProposed')!();
      await waitFor(() => h.calls.length === before + 2, 'the refresh');
      answer();
      await waitFor(() => subjects().join() === shown.join(), 'the answer');
      h.go();
      // Everything the late answer sets off runs before the next timer.
      await new Promise((r) => setTimeout(r));
      await settled();
      expect(subjects()).toEqual(shown);
    }
  });

  it('says where it goes, and marks a reason whose commit is gone', async () => {
    const h = open('dev');
    expect(line()).toContain('3 commits become 2 on dev.');
    const offer = h.offer.bind(h);
    h.offer = (shown) => ({ ...offer(shown)!, ...(shown ? { reasons: [{ hash: 'd'.repeat(40), text: 'Gone' }] } : {}) });
    await click('Look at it');
    expect(line()).toContain('ddddddd (no longer on your branch): Gone');
  });

  it('shows the text that a proposal answers a conflict with', async () => {
    const h = fakeHost();
    const key = { path: 'f.txt', base: '1'.repeat(40), belowHash: '2'.repeat(40), commitHash: '3'.repeat(40) };
    h.question = { ...key, canAnswer: true, merged: 'x' };
    h.proposal = { name: 'Answered', steps: [[A], [B], [C]], dropped: [], onto: 'main', answers: [{ ...key, take: 'text', text: 'both lines' }] };
    render(h);
    await click('Look at it');
    after()[1].click();
    await tick();
    expect(host!.querySelector('.detail')!.textContent).toContain('The proposal answers the conflict in f.txt, with this text:');
    expect(host!.querySelector('.detail .actions pre')!.textContent).toBe('both lines');
    expect(after()[1].textContent).toContain('with its answer');
    expect(button('Ask again')).toBeUndefined();
  });

  it('keeps the way back after Apply while a proposal is looked at', async () => {
    const h = fakeHost();
    h.save({ name: 'Mine', steps: [[A, B], [C]], dropped: [] });
    render(h);
    applyButton().click();
    await waitFor(() => !!button('Go back to the earlier commits'), 'the way back');
    h.proposal = { name: 'More', steps: [[A, C]], dropped: [], onto: 'main' };
    host!.querySelector<HTMLInputElement>('.base input')!.value = 'main';
    host!.querySelector<HTMLInputElement>('.base input')!.dispatchEvent(new Event('input', { bubbles: true }));
    await tick();
    await click('Preview');
    await click('Look at it');
    await click('Back to mine');
    expect(button('Go back to the earlier commits').closest('[hidden]')).toBeNull();
  });
});

describe('pushing from GitHistoryWidget', () => {
  const copy = (more: Record<string, unknown> = {}) => ({
    name: 'fork/x/feature', tip: 'd'.repeat(40), adds: 2, replaces: 1, unseen: 0, isDefault: false,
    commits: [{ hash: 'd'.repeat(40), subject: 'Earlier', author: 'A', seen: true }], ...more,
  });
  const withCopy = (more?: Record<string, unknown>) => {
    const h = fakeHost();
    h.copy = copy(more);
    const preview = h.preview;
    h.preview = (proposal?: string) => ({ ...preview(proposal), branch: 'x/feature' });
    render(h);
    return h;
  };
  const pushes = (h: ReturnType<typeof fakeHost>) => h.sent.filter(([m]) => m === 'git:historyPush').map(([, p]) => p);

  it('replaces the user’s own earlier commits with one press, naming exactly what was on screen', async () => {
    const h = withCopy();
    expect(text()).toContain('Your branch has 2 commits that fork/x/feature does not have. fork/x/feature still has 1 commit');
    button('Push, and replace 1 commit on fork/x/feature').click();
    await waitFor(() => text().includes('Pushed to fork/x/feature.'), 'the push');
    expect(pushes(h)).toEqual([{ branch: 'x/feature', head: 'h1', name: 'fork/x/feature', tip: 'd'.repeat(40) }]);
  });

  it('asks first when commits were never in the branch here, and again when there are others', async () => {
    const h = withCopy({ unseen: 1, commits: [{ hash: 'd'.repeat(40), subject: 'Theirs', author: 'Bo', seen: false }] });
    button('Push, and replace 1 commit on fork/x/feature').click();
    await tick();
    expect(pushes(h)).toEqual([]);
    expect(text()).toContain('BeagleTerm does not know 1 of the commits from your branch here.');
    expect(text()).toContain('Theirs by Bo, not known from your branch here');
    h.copy = copy({ tip: 'e'.repeat(40), unseen: 1 });
    h.refuse = 'remote-moved';
    button('Push all the same').click();
    await waitFor(() => !!button('Fetch') && !button('Fetch').disabled, 'the other commits');
    h.refuse = null;
    expect(button('Push all the same')).toBeUndefined();
    button('Push, and replace 1 commit on fork/x/feature').click();
    await tick();
    button('Push all the same').click();
    await waitFor(() => text().includes('Pushed to'), 'the push');
    expect(pushes(h).map((p) => p.tip)).toEqual(['d'.repeat(40), 'e'.repeat(40)]);
  });

  it('asks before it replaces commits of the main branch', async () => {
    const h = withCopy({ isDefault: true });
    button('Push, and replace 1 commit on fork/x/feature').click();
    await tick();
    expect(text()).toContain('is the main branch of this project');
    button('Cancel').click();
    await tick();
    expect(button('Push all the same')).toBeUndefined();
    expect(pushes(h)).toEqual([]);
  });

  it('says that the remote moved, and offers to fetch', async () => {
    const h = withCopy();
    h.refuse = 'remote-moved';
    button('Push, and replace 1 commit on fork/x/feature').click();
    await waitFor(() => !!button('Fetch') && !button('Fetch').disabled, 'the refusal');
    expect(text()).toContain('Nothing was pushed: fork/x/feature is not where you saw it.');
    button('Fetch').click();
    await waitFor(() => h.sent.some(([m]) => m === 'git:fetch'), 'the fetch');
    expect(h.sent.find(([m]) => m === 'git:fetch')![1]).toEqual({ remote: 'fork' });
  });

  it('keeps what became of a push when an edit takes the offer away meanwhile, and shows it only for that branch', async () => {
    const h = withCopy();
    h.refuse = 'pushed-with-problem';
    h.message = 'the remote end hung up';
    const release = h.hold();
    button('Push, and replace 1 commit on fork/x/feature').click();
    await tick();
    after()[2].click();
    await tick();
    button('Drop').click();
    await tick();
    h.gate = null;
    release();
    await settled();
    await waitFor(() => text().includes('It was pushed to fork/x/feature, but'), 'the outcome');
    expect(text()).toContain('the remote end hung up');
    expect(text()).not.toContain('Nothing was pushed');
    // Also when somebody committed meanwhile, with the commit that it is about.
    h.head = 'h9';
    button('Undo').click();
    await settled();
    await waitFor(() => text().includes('When your branch was at h1:'), 'the commit it is about');
    button('Close').click();
    await tick();
    expect(text()).not.toContain('It was pushed to');
  });

  it('asks in a shallow clone, where it cannot count them all', async () => {
    const h = withCopy({ isShallow: true });
    button('Push, and replace at least 1 commit on fork/x/feature').click();
    await tick();
    expect(text()).toContain('can have more commits than you see here');
    expect(pushes(h)).toEqual([]);
  });

  it('is not offered while the draft has edits: they are not what would be pushed', async () => {
    withCopy();
    after()[2].click();
    await tick();
    button('Drop').click();
    await settled();
    expect(host!.querySelector('.push')).toBeNull();
  });
});
