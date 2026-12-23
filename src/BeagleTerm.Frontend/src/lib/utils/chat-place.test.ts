import { describe, it, expect } from 'vitest';
import { formatChatPlace, parseChatPlace, placeRepoIdentity, type ChatPlace } from './chat-place';

const repo = (over: Partial<ChatPlace> = {}): ChatPlace => ({
  cwd: '/w/shop/src', root: '/w/shop', project: 'shop', projectKey: 'repo:/w/shop', branch: 'main',
  isLinkedWorktree: false, detached: false, git: { dirty: 3, untracked: 0, ahead: 2, behind: 1 }, ...over
});

describe('a chat place, as the daemon sent it (§6.3)', () => {
  it('reads the wire shape, and anything without a cwd is no place', () => {
    const place = parseChatPlace({
      cwd: '/w/shop', root: '/w/shop', project: 'shop', branch: 'main', isLinkedWorktree: true, detached: false,
      git: { dirty: 1, untracked: 2, ahead: null, behind: 0 }
    });
    expect(place).toEqual({
      cwd: '/w/shop', root: '/w/shop', project: 'shop', projectKey: undefined, folder: undefined, branch: 'main',
      isLinkedWorktree: true, detached: false, git: { dirty: 1, untracked: 2, ahead: null, behind: 0 }
    });
    expect(parseChatPlace(null)).toBeNull();
    expect(parseChatPlace({ root: '/w' })).toBeNull();
    expect(parseChatPlace('x')).toBeNull();
  });

  it('treats a missing or malformed git summary as unknown', () => {
    expect(parseChatPlace({ cwd: '/w', root: '/w', git: null })!.git).toBeNull();
    expect(parseChatPlace({ cwd: '/w', root: '/w' })!.git).toBeNull();
    expect(parseChatPlace({ cwd: '/w', root: '/w', git: { dirty: 'x', untracked: 1 } })!.git).toBeNull();
  });
});

describe('the chip words it', () => {
  it('says project · branch and the git marks', () => {
    const v = formatChatPlace(repo());
    expect(v.text).toBe('shop · main ●3 ↑2 ↓1');
    expect(v.marks).toEqual(['●3', '↑2', '↓1']);
    expect(v.state).toBeNull();
  });

  it('counts untracked files apart from changes', () => {
    expect(formatChatPlace(repo({ git: { dirty: 0, untracked: 4, ahead: null, behind: null } })).text).toBe('shop · main +4');
  });

  it('shows unknown git as "–", never as clean', () => {
    const v = formatChatPlace(repo({ git: null }));
    expect(v.text).toBe('shop · main –');
    expect(v.state).toBe('–');
    expect(v.title).toContain('git state unknown');
  });

  it('marks a known, clean tree as clean', () => {
    const v = formatChatPlace(repo({ git: { dirty: 0, untracked: 0, ahead: 0, behind: 0 } }));
    expect(v.state).toBe('✓');
    expect(v.text).toBe('shop · main ✓');
  });

  it('names a detached HEAD as such', () => {
    expect(formatChatPlace(repo({ branch: undefined, detached: true })).branch).toBe('detached');
  });

  it('outside a repository shows the folder and no git state at all', () => {
    const v = formatChatPlace({ cwd: '/home/me/notes', folder: '~/notes', isLinkedWorktree: false, detached: false, git: null });
    expect(v.text).toBe('~/notes');
    expect(v.inRepo).toBe(false);
    expect(v.state).toBeNull();
  });

  it('falls back to the cwd\'s last folder when the daemon named neither', () => {
    expect(formatChatPlace({ cwd: 'C:\\work\\api\\', isLinkedWorktree: false, detached: false, git: null }).name).toBe('api');
  });

  it('says in its title when there is no upstream', () => {
    expect(formatChatPlace(repo({ git: { dirty: 0, untracked: 0, ahead: null, behind: null } })).title).toContain('no upstream');
  });
});

describe('the place as a repository identity (rail, dock, pane titles)', () => {
  it('is the daemon\'s facts, and nothing outside a repository', () => {
    expect(placeRepoIdentity(repo({ isLinkedWorktree: true }))).toEqual({
      state: 'repo', root: '/w/shop', branch: 'main', isLinkedWorktree: true, detached: false, projectKey: 'repo:/w/shop'
    });
    expect(placeRepoIdentity({ cwd: '/work', isLinkedWorktree: false, detached: false, git: null })).toBeUndefined();
  });
});
