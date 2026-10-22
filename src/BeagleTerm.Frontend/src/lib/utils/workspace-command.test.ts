import { describe, it, expect } from 'vitest';
import { parseWorkspaceCommand, WORKSPACE_USAGE } from './workspace-command';

describe('parseWorkspaceCommand', () => {
  it('ignores other input', () => {
    expect(parseWorkspaceCommand('/workspaces')).toBeNull();
    expect(parseWorkspaceCommand('ls')).toBeNull();
  });
  it('parses the three actions', () => {
    expect(parseWorkspaceCommand('/workspace list')).toEqual({ action: 'list' });
    expect(parseWorkspaceCommand('/workspace open w1')).toEqual({ action: 'open', workspaceId: 'w1', reattach: false });
    expect(parseWorkspaceCommand('/workspace open w1 --reattach')).toEqual({ action: 'open', workspaceId: 'w1', reattach: true });
    expect(parseWorkspaceCommand('/workspace publish w1 My Work')).toEqual({ action: 'publish', workspaceId: 'w1', name: 'My Work' });
  });
  it('answers usage for anything it cannot run', () => {
    for (const bad of ['/workspace', '/workspace open', '/workspace open ../x', '/workspace publish w1', '/workspace nope'])
      expect(parseWorkspaceCommand(bad)).toBe(WORKSPACE_USAGE);
  });
});
