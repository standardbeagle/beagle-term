import { describe, it, expect, vi } from 'vitest';
import {
  actionMatches, actionMenuItems, actionSearchHits, actionsFor, actionSourceHint, actionTooltip, askerProcessOf, parseRunState,
  parseUiActions, projectRootOf, questionFromRun, RUN_QUESTION_WINDOW_MS, toastsForRun, type UiAction
} from './ui-actions';

const raw = (id: string, over: Record<string, unknown> = {}) => ({
  id, title: id.toUpperCase(), targets: ['folder'], when: 'any', command: ['true'], source: 'installed', ...over
});

describe('parseUiActions', () => {
  it('keeps well-formed actions in the daemon\'s order and drops malformed or repeated ones', () => {
    const list = parseUiActions([
      raw('a'),
      { id: 'no-title', targets: ['folder'] },
      raw('b', { targets: ['nowhere'] }),
      raw('a', { title: 'again' }),
      null,
      raw('c', { targets: ['palette', 'host', 'bogus'], source: 'terminal', ownerName: 'build', description: 'd' })
    ]);
    expect(list.map((a) => a.id)).toEqual(['a', 'c']);
    expect(list[1]).toMatchObject({ targets: ['palette', 'host'], source: 'terminal', ownerName: 'build', description: 'd' });
  });

  it('answers nothing for a missing list', () => {
    expect(parseUiActions(undefined)).toEqual([]);
  });
});

describe('actionsFor', () => {
  const list = parseUiActions([
    raw('folder-any'),
    raw('folder-no', { applicable: false, reason: 'not a repository' }),
    raw('folder-yes', { applicable: true }),
    raw('palette', { targets: ['palette'] })
  ]);

  it('offers the actions naming the place, minus those the daemon said do not apply', () => {
    expect(actionsFor(list, 'folder').map((a) => a.id)).toEqual(['folder-any', 'folder-yes']);
    expect(actionsFor(list, 'palette').map((a) => a.id)).toEqual(['palette']);
    expect(actionsFor(list, 'host')).toEqual([]);
  });
});

describe('labels', () => {
  it('names a terminal\'s action by its terminal and an installed one by who installed it, never a bundled one', () => {
    const [t, i, w, b] = parseUiActions([raw('t', { source: 'terminal', ownerName: 'claude', description: 'Lint it' }),
      raw('i'), raw('w', { installedBy: 'codex' }), raw('b', { source: 'bundled' })]);
    expect(actionSourceHint(t)).toBe('from claude');
    expect(actionTooltip(t)).toBe('Lint it — from claude');
    expect(actionSourceHint(i)).toBe('installed');
    expect(actionTooltip(w)).toBe('installed by codex');
    expect(actionSourceHint(b)).toBeNull();
    expect(actionTooltip(b)).toBe('B');
  });

  it('makes one item per action that runs it', () => {
    const run = vi.fn();
    const list = parseUiActions([raw('a'), raw('b')]);
    const items = actionMenuItems(list, run);
    expect(items.map((i) => i.label)).toEqual(['A', 'B']);
    items[1].run();
    expect(run).toHaveBeenCalledWith(list[1]);
  });

  it('matches a palette query against title and description words', () => {
    const [a] = parseUiActions([raw('new-agent', { title: 'New agent here', description: 'In a worktree' })]);
    expect(actionMatches(a, 'new ag')).toBe(true);
    expect(actionMatches(a, 'worktree')).toBe(true);
    expect(actionMatches(a, 'remove')).toBe(false);
    expect(actionMatches(a, '')).toBe(false);
  });
});

describe('a run\'s report', () => {
  it('shows a result toast in its tone', () => {
    const run = parseRunState({ runId: 'r1', actionId: 'x', title: 'Lint', state: 'done', result: { toast: '3 files', tone: 'warn' } })!;
    expect(toastsForRun(run)).toEqual([{ key: 'r1:toast:3 files', title: 'Lint', message: '3 files', severity: 'warning' }]);
  });

  it('shows a failed run as an error naming the action and its exit code', () => {
    const run = parseRunState({ runId: 'r2', actionId: 'x', title: 'Lint', state: 'failed', exitCode: 2 })!;
    expect(toastsForRun(run)).toEqual([{ key: 'r2:failed', title: '"Lint" failed', message: 'It exited with code 2.', severity: 'error' }]);
  });

  it('a running report with no toast shows nothing', () => {
    expect(toastsForRun(parseRunState({ runId: 'r3', title: 'Lint', state: 'running' })!)).toEqual([]);
    const asked = parseRunState({ runId: 'r4', title: 'New agent here…', state: 'done', result: { toast: 'Worktree x', tone: 'ok' } })!;
    expect(toastsForRun(asked)[0].title).toBe('New agent here');
  });

  it('refuses a report with no run id', () => {
    expect(parseRunState({ title: 'x' })).toBeNull();
  });
});

describe('questions from a run', () => {
  const now = 1_000_000;
  const runs = [
    { runId: 'r1', processId: 'p-run', startedAt: now - 5_000, ended: false },
    { runId: 'r2', processId: 'p-old', startedAt: now - RUN_QUESTION_WINDOW_MS - 1, ended: false },
    { runId: 'r3', processId: 'p-ended', startedAt: now - 1_000, ended: true }
  ];
  const post = (key: string, processId: string | null) => ({ key, kind: 'post', post: { from: { processId } } });

  it('finds the asker of a post and a surface', () => {
    expect(askerProcessOf(post('k', 'p1'))).toBe('p1');
    expect(askerProcessOf({ key: 's', kind: 'surface', surface: { ownerProcessId: 'p2' } })).toBe('p2');
    expect(askerProcessOf({ key: 't', kind: 'thread' })).toBeNull();
  });

  it('opens a question asked by a run started a moment ago, once', () => {
    const items = [post('other', 'p-x'), post('mine', 'p-run')];
    expect(questionFromRun(items, runs, now, new Set())).toBe('mine');
    expect(questionFromRun(items, runs, now, new Set(['mine']))).toBeNull();
  });

  it('leaves alone a question from a run that ended or started long ago', () => {
    expect(questionFromRun([post('a', 'p-old'), post('b', 'p-ended')], runs, now, new Set())).toBeNull();
  });
});

// A type-level check that the record is what the contract names.
const _shape: UiAction = { id: 'x', title: 'X', targets: ['host'], when: 'any', source: 'bundled' };
void _shape;

describe('projectRootOf', () => {
  it('reads the root from the daemon\'s key, else the main working tree', () => {
    expect(projectRootOf({ key: 'repo:/src/app' })).toBe('/src/app');
    expect(projectRootOf({ key: 'folder:/work/x' })).toBe('/work/x');
    expect(projectRootOf({ key: 'origin:github.com/a/b', features: [
      { root: '/wt/feat', isLinkedWorktree: true }, { root: '/src/b', isLinkedWorktree: false }
    ] })).toBe('/src/b');
    expect(projectRootOf({ key: 'origin:x', features: [] })).toBeNull();
  });
});

describe('actionSearchHits', () => {
  it('lists the actions a query names, a title match first, and runs the one chosen', () => {
    const run = vi.fn();
    const list = parseUiActions([
      raw('a', { title: 'New agent here', targets: ['palette'], description: 'In a new worktree', source: 'bundled' }),
      raw('b', { title: 'Remove this worktree', targets: ['palette'] }),
      raw('c', { title: 'Lint', targets: ['palette'] })
    ]);
    const hits = actionSearchHits('worktree', list, run);
    expect(hits.map((h) => [h.title, h.score])).toEqual([['New agent here', 0.65], ['Remove this worktree', 0.65]]);
    expect(actionSearchHits('new', list, run)[0]).toMatchObject({ title: 'New agent here', score: 0.85, detail: 'In a new worktree', badge: 'action' });
    const hit = actionSearchHits('lint', list, run)[0];
    expect(hit.detail).toBe('installed');
    (hit.activate as { run: () => void }).run();
    expect(run).toHaveBeenCalledWith(list[2]);
  });
});
