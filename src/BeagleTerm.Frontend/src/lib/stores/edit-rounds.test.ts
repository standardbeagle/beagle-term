import { beforeEach, describe, expect, it, vi } from 'vitest';

const { desktopStore } = vi.hoisted(() => ({
  desktopStore: {
    locateDaemonProcessPane: vi.fn((pid: string) => (pid === 'term' ? { desktopId: 'd1', processId: 'p1' } : undefined))
  }
}));
vi.mock('./desktop.svelte', () => ({ desktopStore }));

import { editRounds, linkFromPayload, outcomeOf, type EditRoundHost } from './edit-rounds.svelte';
import type { Post } from './posts.svelte';

function roundPost(protocol: 'edit' | 'offer', id = 'post-1'): Post {
  return {
    id, hostKey: 'local', from: { processId: 'term' },
    round: { protocol, id: protocol === 'edit' ? 'e_abc' : 'e_off', path: '/w/plan.md', line: 3, column: null }
  } as unknown as Post;
}

function host() {
  const seen: { linkWhenOpened?: unknown } = {};
  const overlays = {
    getOrCreateOverlay: vi.fn(() => ({ id: 'overlay' })),
    openEditor: vi.fn(() => { seen.linkWhenOpened = editRounds.linkFor('d1', '/w/plan.md'); }),
    openViewer: vi.fn()
  } as unknown as EditRoundHost;
  return { overlays, seen };
}

const answered = vi.fn(async () => null as string | null);

beforeEach(() => {
  editRounds.reset();
  answered.mockClear();
  editRounds.useAnswerer(answered);
});

const outcomes = () => answered.mock.calls.map((c) => (c as unknown[])[1]);

describe('edit rounds', () => {
  it('links the round before the editor opens, so the row it records carries the round', () => {
    const { overlays, seen } = host();
    expect(editRounds.open(roundPost('edit'), overlays)).toBeNull();
    expect(seen.linkWhenOpened).toMatchObject({ postId: 'post-1', hostKey: 'local', roundId: 'e_abc', path: '/w/plan.md' });
    expect(answered).not.toHaveBeenCalled();
    // Told that the round is linked: the file it takes the place of may have the same path, on another host.
    expect(overlays.openEditor).toHaveBeenCalledWith(expect.anything(), '/w/plan.md', expect.objectContaining({ forRound: true }));
  });

  it('closing reports cancelled, saved, or a standing conflict, which outranks an earlier save', () => {
    const { overlays } = host();
    editRounds.open(roundPost('edit'), overlays);
    editRounds.closed('d1', '/w/plan.md');
    editRounds.open(roundPost('edit', 'post-2'), overlays);
    editRounds.saved('d1', '/w/plan.md');
    editRounds.closed('d1', null);
    editRounds.open(roundPost('edit', 'post-3'), overlays);
    editRounds.saved('d1', '/w/plan.md');
    editRounds.conflict('d1', '/w/plan.md', true);
    editRounds.closed('d1', '/w/plan.md');
    expect(outcomes()).toEqual([
      { edit: { outcome: 'cancelled' } }, { edit: { outcome: 'saved' } }, { edit: { outcome: 'conflict' } }
    ]);
  });

  it('a conflict settled by an overwrite (a save) or a reload is no conflict', () => {
    const { overlays } = host();
    editRounds.open(roundPost('edit'), overlays);
    editRounds.conflict('d1', '/w/plan.md', true);
    editRounds.saved('d1', '/w/plan.md');
    expect(editRounds.linkFor('d1', '/w/plan.md')).toMatchObject({ saved: true, conflict: false });
    editRounds.conflict('d1', '/w/plan.md', true);
    editRounds.conflict('d1', '/w/plan.md', false);
    editRounds.closed('d1', '/w/plan.md');
    expect(outcomes()).toEqual([{ edit: { outcome: 'saved' } }]);
  });

  it('ending the round from a conflict answers conflict at once and leaves the editor answering nothing', () => {
    const { overlays } = host();
    editRounds.open(roundPost('edit'), overlays);
    editRounds.conflict('d1', '/w/plan.md', true);
    expect(editRounds.answers('d1', '/w/plan.md')).toBe(true);
    editRounds.endInConflict('d1', '/w/plan.md');
    expect(editRounds.answers('d1', '/w/plan.md')).toBe(false);
    editRounds.closed('d1', '/w/plan.md');
    expect(outcomes()).toEqual([{ edit: { outcome: 'conflict' } }]);
  });

  it('tells the overlay manager when a link changes, so the row is re-recorded', () => {
    const { overlays } = host();
    const changed = vi.fn();
    editRounds.onChange(changed);
    editRounds.open(roundPost('edit'), overlays);
    editRounds.saved('d1', '/w/plan.md');
    editRounds.conflict('d1', '/w/plan.md', true);
    editRounds.conflict('d1', '/w/plan.md', true); // no change, no record
    expect(changed.mock.calls).toEqual([['d1'], ['d1']]);
  });

  it('a reload restores the link from the editor row, and closing then answers the same round', () => {
    const { overlays } = host();
    editRounds.open(roundPost('edit'), overlays);
    editRounds.saved('d1', '/w/plan.md');
    const persisted = JSON.parse(JSON.stringify(editRounds.linkFor('d1', '/w/plan.md')));
    editRounds.reset(); // the window reloaded
    editRounds.useAnswerer(answered);
    editRounds.restore('d1', '/w/plan.md', persisted);
    editRounds.closed('d1', '/w/plan.md');
    expect(answered).toHaveBeenCalledWith(expect.objectContaining({ postId: 'post-1', hostKey: 'local', saved: true }),
      { edit: { outcome: 'saved' } });
  });

  it('a row for another file, or a malformed one, links nothing', () => {
    expect(linkFromPayload({ postId: 'p', hostKey: 'h', roundId: 'e', path: '/other' }, '/w/plan.md')).toBeNull();
    expect(linkFromPayload({ postId: 'p' }, '/w/plan.md')).toBeNull();
    expect(linkFromPayload('nope', '/w/plan.md')).toBeNull();
    editRounds.restore('d1', '/w/plan.md', { postId: 'p', hostKey: 'h', roundId: 'e', path: '/other' });
    expect(editRounds.answers('d1', '/w/plan.md')).toBe(false);
  });

  it('opening another round on the same desktop ends the one the editor was answering', () => {
    const { overlays } = host();
    editRounds.open(roundPost('edit'), overlays);
    editRounds.open(roundPost('edit', 'post-2'), overlays);
    expect(answered).toHaveBeenCalledWith(expect.objectContaining({ postId: 'post-1' }), { edit: { outcome: 'cancelled' } });
    expect(editRounds.linkFor('d1', '/w/plan.md')?.postId).toBe('post-2');
  });

  it('a file offer opens the viewer and reports it opened; a round off any desktop says why', () => {
    const { overlays } = host();
    expect(editRounds.open(roundPost('offer'), overlays)).toBeNull();
    expect(overlays.openViewer).toHaveBeenCalled();
    expect(outcomes()).toEqual([{ edit: { outcome: 'opened' } }]);
    const elsewhere = { ...roundPost('edit'), from: { processId: 'gone' } } as unknown as Post;
    expect(editRounds.open(elsewhere, overlays)).toMatch(/not on an open desktop/);
  });

  it('outcomeOf: conflict, then saved, then cancelled', () => {
    expect(outcomeOf({ saved: true, conflict: true })).toBe('conflict');
    expect(outcomeOf({ saved: true, conflict: false })).toBe('saved');
    expect(outcomeOf({ saved: false, conflict: false })).toBe('cancelled');
  });
});
