import { beforeEach, describe, expect, it, vi } from 'vitest';

const m = vi.hoisted(() => ({
  desktop: { activeDesktopId: 'd1' as string | null, createPtyProcess: vi.fn() },
  links: new Map<string, unknown>(), managers: {} as Record<string, string>, beside: undefined as string | undefined, close: vi.fn()
}));
vi.mock('./desktop.svelte', () => ({ desktopStore: m.desktop }));
vi.mock('./host-links.svelte', () => ({ hostLinks: { get: (k: string) => m.links.get(k), managerOn: (k: string) => m.managers[k] } }));
vi.mock('./plan-view.svelte', () => ({ planView: { close: m.close } }));
vi.mock('$lib/utils/connection-summary', () => ({ preferredManagerFor: () => m.beside }));
vi.mock('$lib/utils/host-name', () => ({ hostLabelOf: (k: string) => k }));

import { bindTalkChats, openTalk } from './project-talk-open';
import type { TalkLaunch } from '$lib/utils/project-talk';

const PTY: TalkLaunch = { kind: 'pty', command: 'claude', args: ['x'], prompt: null, model: null, effort: null, cwd: '/w', name: 'Plan work: web' };
const ACP: TalkLaunch = { ...PTY, kind: 'acp', command: 'codex', args: [], prompt: 'Plan', model: 'gpt-x', effort: 'low' };
const chats = { getOrCreateOverlay: vi.fn(() => 'overlay' as never), handlePtyRequest: vi.fn() };

beforeEach(() => {
  vi.clearAllMocks();
  Object.assign(m, { managers: {}, beside: undefined });
  m.desktop.activeDesktopId = 'd1';
  m.links.clear();
  bindTalkChats(chats);
});

describe('opening a talk about a project', () => {
  it('is a tile the user opened, in the project’s folder, through the connection with its host', async () => {
    expect(await openTalk('local', PTY)).toBeNull();
    expect(m.desktop.createPtyProcess).toHaveBeenLastCalledWith('d1', 'claude', ['x'], undefined, { name: 'Plan work: web', byUser: true, cwd: '/w' });
    m.links.set('dev@basebox:22', { connectionKey: 'dev@basebox:22', connectionKind: 'ssh', uri: 'ssh://dev@basebox' });
    expect(await openTalk('dev@basebox:22', PTY)).toBeNull();
    expect(m.desktop.createPtyProcess.mock.lastCall![4]).toMatchObject({ source: { kind: 'ssh', uri: 'ssh://dev@basebox' } });
  });

  it('never starts a remote project’s terminal on this computer', async () => {
    expect(await openTalk('dev@basebox:22', PTY)).toContain('not connected to dev@basebox:22');
    expect(m.desktop.createPtyProcess).not.toHaveBeenCalled();
    expect(m.close).not.toHaveBeenCalled();
  });

  it('is a chat on a session of the host, the one on this desktop first', async () => {
    m.managers.local = 'sm-any';
    await openTalk('local', ACP);
    expect(chats.handlePtyRequest).toHaveBeenLastCalledWith('overlay', { type: 'acp', command: 'codex', args: [], initialPrompt: 'Plan', model: 'gpt-x', effort: 'low', cwd: '/w', sessionManagerId: 'sm-any' });
    m.beside = 'sm-here';
    await openTalk('local', { ...ACP, kind: 'claude', command: null });
    expect(chats.handlePtyRequest.mock.lastCall![1]).toMatchObject({ type: 'claude', sessionManagerId: 'sm-here' });
  });

  it('leaves the page only when there is something to show', async () => {
    expect(await openTalk('local', ACP)).toContain('There is no open tab on local for a chat');
    m.desktop.activeDesktopId = null;
    expect(await openTalk('local', PTY)).toContain('There is no open desktop');
    expect(m.close).not.toHaveBeenCalled();
  });
});
