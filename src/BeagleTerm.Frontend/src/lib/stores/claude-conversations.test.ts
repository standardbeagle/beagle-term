import { describe, it, expect } from 'vitest';
import { flagsToPassOn, nestConversations, parseResumeCommand, type ClaudeConversation } from './claude-conversations';

const ID = '11111111-2222-4333-8444-555555555555';

describe('parseResumeCommand', () => {
  it('opens the list, searches it, or names one conversation', () => {
    expect(parseResumeCommand('/resume')).toEqual({ query: '' });
    expect(parseResumeCommand('  /resume  the parser ')).toEqual({ query: 'the parser' });
    expect(parseResumeCommand(`/resume ${ID.toUpperCase()}`)).toEqual({ pick: ID });
  });

  it('leaves everything else to Claude', () => {
    for (const text of ['/resumes', 'please /resume', '/res', 'resume']) expect(parseResumeCommand(text)).toBeNull();
  });
});

describe('flagsToPassOn', () => {
  it('passes on what the chat was started with, and nothing that names a conversation or a prompt', () => {
    expect(flagsToPassOn(['--model', 'opus', '--resume', ID, '--append-system-prompt', 'x', '--dangerously-skip-permissions', '--effort=high'], {}))
      .toEqual(['--model', 'opus', '--dangerously-skip-permissions', '--effort', 'high']);
  });

  it('puts what was chosen since in place of what it was started with', () => {
    expect(flagsToPassOn(['--model=opus', '--dangerously-skip-permissions'], { model: 'sonnet', permissionMode: 'plan' }))
      .toEqual(['--model', 'sonnet', '--permission-mode', 'plan']);
  });

  it('takes the extra directories along, and an effort chosen since, also when that is the default', () => {
    const args = ['--effort', 'high', '--add-dir', '/a', '/b', '--add-dir=/c'];
    const dirs = ['--add-dir', '/a', '--add-dir', '/b', '--add-dir', '/c'];
    expect(flagsToPassOn(args, {})).toEqual(['--effort', 'high', ...dirs]);
    expect(flagsToPassOn(args, { effort: 'low' })).toEqual([...dirs, '--effort', 'low']);
    expect(flagsToPassOn(args, { effort: null })).toEqual(dirs);
    expect(flagsToPassOn(['--effort', 'default'], {}), 'no level the CLI takes').toEqual([]);
  });
});

describe('nestConversations', () => {
  const c = (id: string, parentId?: string): ClaudeConversation =>
    ({ id, title: id, lastActivity: '2026-12-28T10:00:00Z', cwd: '/w', folderExists: true, state: 'closed', parentId });
  const shape = (items: ClaudeConversation[]) => nestConversations(items).map((r) => `${r.depth}${r.conversation.id}`);

  it('puts threads under the chat they came from, where the newest of them stands', () => {
    expect(shape([c('t2', 'a'), c('b'), c('a'), c('t1', 'a'), c('t3', 't1')])).toEqual(['0a', '1t2', '1t1', '2t3', '0b']);
  });

  it('shows a thread whose chat is not in the list, and each conversation once whatever the parents say', () => {
    expect(shape([c('t', 'missing')])).toEqual(['0t']);
    expect(shape([c('x', 'y'), c('y', 'x')]).map((r) => r.slice(1)).sort()).toEqual(['x', 'y']);
  });
});
