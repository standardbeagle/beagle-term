import { describe, expect, it } from 'vitest';
import { commandList, commandText, filterCommands } from './commands-model';

const reply = {
  agent: 'claude',
  common: [
    { name: 'clear', description: 'Start a new conversation', source: 'builtin' },
    { name: 'compact', description: 'Summarize the conversation', source: 'builtin' },
    { name: 'resume', description: 'Resume a conversation', source: 'builtin' },
    { name: 'context', description: 'Show context usage', source: 'builtin' }
  ],
  available: [
    { name: 'fix-issue', description: 'Fix a GitHub issue', source: 'user' },
    { name: 'tools:compact-logs', description: 'Shrink logs', source: 'plugin' },
    { name: 'tools:ship-it', description: null, source: 'plugin' },
    { name: 'compact', description: 'a duplicate of a built-in', source: 'user' },
    { name: 'bad name with spaces', description: 'x', source: 'user' },
    { name: 'review', description: 'Summarize the PR', source: 'weird' }
  ],
  truncated: false
};

describe('the commands sheet’s list', () => {
  it('puts the agent’s common built-ins first, in order, then the host’s commands, each name once', () => {
    const l = commandList(reply);
    expect(l.agent).toBe('claude');
    expect(l.commands.map((c) => c.name)).toEqual([
      'clear', 'compact', 'resume', 'context', 'fix-issue', 'tools:compact-logs', 'tools:ship-it', 'review'
    ]);
    expect(l.commands.find((c) => c.name === 'compact')!.source).toBe('builtin');
    // An unknown source is taken as the user's; a name that is not a command name is dropped.
    expect(l.commands.find((c) => c.name === 'review')!.source).toBe('user');
  });

  it('is empty for no agent or a malformed reply', () => {
    expect(commandList({ agent: null, common: [], available: [] })).toEqual({ agent: null, commands: [], truncated: false });
    expect(commandList(null).commands).toEqual([]);
    expect(commandList({ common: 'x', available: [1, null, { name: 3 }] }).commands).toEqual([]);
  });

  it('filters: name prefix, then a name segment or substring, then the description — keeping the list order', () => {
    const l = commandList(reply).commands;
    expect(filterCommands(l, '').length).toBe(l.length);
    expect(filterCommands(l, '/comp').map((c) => c.name)).toEqual(['compact', 'tools:compact-logs']);
    expect(filterCommands(l, 'CO').map((c) => c.name)).toEqual(['compact', 'context', 'tools:compact-logs', 'clear', 'resume']);
    expect(filterCommands(l, 'ship').map((c) => c.name)).toEqual(['tools:ship-it']);
    expect(filterCommands(l, 'issue').map((c) => c.name)).toEqual(['fix-issue']);
    // A description match comes after every name match.
    expect(filterCommands(l, 'summar').map((c) => c.name)).toEqual(['compact', 'review']);
    expect(filterCommands(l, 'zzz')).toEqual([]);
  });

  it('a tap types the command and a space, never Enter', () => {
    expect(commandText({ name: 'compact' })).toBe('/compact ');
    expect(commandText({ name: 'tools:sync' })).toBe('/tools:sync ');
  });
});
