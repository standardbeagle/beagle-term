import { describe, expect, it } from 'vitest';
import { ago, answerLines, groupReviews, NO_PROJECT, parseArchived, pendingOf, reviewPlaceName, type ArchivedReview } from './review-list';
import type { Surface } from '$lib/stores/surfaces.svelte';

const surface = (id: string, over: Partial<Surface> = {}): Surface => ({
  id, ownerProcessId: 'p1', kind: 'markdown', placement: 'panel', data: {}, actions: [], state: 'fresh', seq: 1,
  sessionManagerId: 'sm1', ...over
} as Surface);

const wireEntry = (over: Record<string, unknown> = {}) => ({
  archiveId: 'rv-1', id: 'plan', ownerProcessId: 'p1', emitter: { name: 'claude' }, kind: 'markdown', title: 'Plan',
  outcome: 'submitted', actionId: 'approve', actionLabel: 'Approve', values: { comment: 'ok' },
  cwd: '/src/app', repo: { state: 'repo', root: '/src/app', originUrl: 'github.com/acme/app' },
  askedAt: '2026-12-01T10:00:00Z', closedAt: '2026-12-01T10:05:00Z', saved: true, ...over
});

const archived = (over: Record<string, unknown> = {}) => parseArchived(wireEntry(over), 'sm1')!;

describe('parseArchived', () => {
  it('reads an entry, stamped with the host it came through', () => {
    expect(archived()).toMatchObject({
      archiveId: 'rv-1', emitterName: 'claude', outcome: 'submitted', actionLabel: 'Approve', saved: true, sessionManagerId: 'sm1'
    });
    expect(archived().data).toBeUndefined();
    expect(archived({ saved: false }).saved).toBe(false);
  });

  it('refuses what is not an entry', () => {
    expect(parseArchived(null, 'sm1')).toBeNull();
    expect(parseArchived(wireEntry({ outcome: 'deleted' }), 'sm1')).toBeNull();
    expect(parseArchived(wireEntry({ archiveId: 7 }), 'sm1')).toBeNull();
    expect(parseArchived(wireEntry({ closedAt: undefined }), 'sm1')).toBeNull();
  });
});

describe('pendingOf', () => {
  it('lists what the daemon marked pending, oldest first, never an answered or ended one', () => {
    const all = [
      surface('b', { review: { state: 'pending', since: '2026-12-01T10:02:00Z' } }),
      surface('a', { review: { state: 'pending', since: '2026-12-01T10:01:00Z', cwd: '/x' } }),
      surface('done', { review: { state: 'submitted', since: '2026-12-01T10:00:00Z' } }),
      surface('ended', { state: 'closed', review: { state: 'pending', since: '2026-12-01T10:00:00Z' } }),
      surface('note')
    ];
    expect(pendingOf(all).map((p) => p.surface.id)).toEqual(['a', 'b']);
    expect(pendingOf(all)[0].cwd).toBe('/x');
  });

  it('never lists a finished interview, whatever review mark it still carries', () => {
    // interview_done redraws the surface, and a redraw keeps a pending mark: three finished samples
    // sat under To review as "waiting for your answer" with an Answer button.
    const pending = { state: 'pending' as const, since: '2026-12-01T10:00:00Z' };
    const all = [
      surface('done', { kind: 'frame', data: { app: 'beagle-interview/1', status: 'done' }, review: pending }),
      surface('asking', { kind: 'frame', data: { app: 'beagle-interview/1', status: 'asking' }, review: pending })
    ];
    expect(pendingOf(all).map((p) => p.surface.id)).toEqual(['asking']);
  });
});

describe('groupReviews', () => {
  it('files pending and archived reviews under the project, pending groups first', () => {
    const pending = pendingOf([
      surface('q', { review: { state: 'pending', since: '2026-12-01T09:00:00Z', cwd: '/work/scratch' } })
    ]);
    const list: ArchivedReview[] = [
      archived({ archiveId: 'rv-old', closedAt: '2026-12-01T08:00:00Z' }),
      archived({ archiveId: 'rv-new', closedAt: '2026-12-01T11:00:00Z' }),
      archived({ archiveId: 'rv-none', cwd: null, repo: null })
    ];
    const groups = groupReviews(pending, list, () => 'local');
    expect(groups.map((g) => g.key)).toEqual(['folder:local|/work/scratch', 'origin:github.com/acme/app', NO_PROJECT]);
    expect(groups[0]).toMatchObject({ name: 'scratch', path: '/work/scratch' });
    expect(groups[1].archived.map((a) => a.archiveId)).toEqual(['rv-new', 'rv-old']);
    expect(groups[2].name).toBe('No project');
  });

  it('files one Windows folder once however its path is cased', () => {
    const upper = archived({ archiveId: 'rv-a', repo: null, cwd: 'C:\\WINDOWS\\ServiceProfiles\\NetworkService' });
    const lower = archived({ archiveId: 'rv-b', repo: null, cwd: 'C:\\Windows\\ServiceProfiles\\NetworkService\\' });
    const posix = archived({ archiveId: 'rv-c', repo: null, cwd: '/Src/App' });
    const posix2 = archived({ archiveId: 'rv-d', repo: null, cwd: '/src/app' });
    const groups = groupReviews([], [upper, lower, posix, posix2], () => 'local');
    expect(groups).toHaveLength(3);
    expect(groups.find((g) => g.archived.length === 2)?.archived.map((a) => a.archiveId).sort()).toEqual(['rv-a', 'rv-b']);
  });

  it('keys a repository without an origin by host, as the Projects lens does', () => {
    const local = archived({ repo: { state: 'repo', root: '/src/app' } });
    expect(groupReviews([], [local], () => 'wsl:Ubuntu')[0].key).toBe('local:wsl:Ubuntu|/src/app');
  });
});

describe('answerLines', () => {
  it('shows the pressed action and the form values under their labels', () => {
    const lines = answerLines({
      ...archived({ values: { comment: 'split commit 2', sid: 'x' } }),
      data: { fields: [{ name: 'comment', label: 'Comment' }] }
    });
    expect(lines).toEqual([{ label: 'Answer', value: 'Approve' }, { label: 'Comment', value: 'split commit 2' }]);
  });

  it("names an interview's answers by question, and options by label", () => {
    const lines = answerLines({
      ...archived({ actionId: 'answer', actionLabel: null,
        values: { answers: { db: 'pg', tests: { skipped: true }, more: { leftEmpty: true } }, round: 2 } }),
      data: { questions: [{ id: 'db', title: 'Which database?', options: [{ id: 'pg', label: 'Postgres' }] }, { id: 'tests', title: 'Tests?' }, { id: 'more', title: 'Anything else?' }] }
    });
    expect(lines).toEqual([
      { label: 'Answer', value: 'answer' },
      { label: 'Which database?', value: 'Postgres' },
      { label: 'Tests?', value: '(skipped)' },
      { label: 'Anything else?', value: '(left empty)' }
    ]);
  });

  it('has nothing to say for a review that was not answered', () => {
    expect(answerLines(archived({ outcome: 'dismissed', actionId: null, actionLabel: null }))).toEqual([]);
  });
});

describe('reviewPlaceName / ago', () => {
  it('names the project, else the folder', () => {
    expect(reviewPlaceName({ state: 'repo', root: '/src/app', originUrl: 'github.com/acme/app' } as never, '/x')).toBe('app');
    expect(reviewPlaceName(null, '/home/me/notes')).toBe('notes');
    expect(reviewPlaceName(null, null)).toBeNull();
  });

  it('says how long ago', () => {
    const now = Date.parse('2026-12-01T12:00:00Z');
    expect(ago('2026-12-01T11:59:30Z', now)).toBe('now');
    expect(ago('2026-12-01T11:45:00Z', now)).toBe('15m');
    expect(ago('2026-12-01T09:00:00Z', now)).toBe('3h');
    expect(ago('2026-11-28T12:00:00Z', now)).toBe('3d');
    expect(ago('garbage', now)).toBe('');
  });
});
