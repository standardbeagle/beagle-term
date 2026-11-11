import { describe, it, expect } from 'vitest';
import { parseTaskCommand, TASK_USAGE } from './task-command';

describe('parseTaskCommand', () => {
  it('ignores anything that is not /task', () => {
    expect(parseTaskCommand('/tile htop')).toBeNull();
    expect(parseTaskCommand('/tasks')).toBeNull();
    expect(parseTaskCommand('ls')).toBeNull();
  });

  it('takes the title from the words and defaults the worker to an agent', () => {
    expect(parseTaskCommand('/task Fix the login bug')).toEqual({
      title: 'Fix the login bug', base: null, command: 'claude', args: [], line: 'claude'
    });
  });

  it('reads --base anywhere in the title and a worker after --', () => {
    expect(parseTaskCommand('/task --base release/1.2 Backport -- codex --yolo')).toEqual({
      title: 'Backport', base: 'release/1.2', command: 'codex', args: ['--yolo'], line: 'codex --yolo'
    });
  });

  // The host expands the worker line (`~`, `$VAR`, globs), which depends on what was quoted.
  it('keeps the worker line as typed, quotes and all', () => {
    expect(parseTaskCommand("/task Tidy -- vim '~/a b' $NOTES")).toMatchObject({
      command: 'vim', args: ['~/a b', '$NOTES'], line: "vim '~/a b' $NOTES"
    });
  });

  it('asks for usage rather than guessing', () => {
    expect(parseTaskCommand('/task')).toBe(TASK_USAGE);
    expect(parseTaskCommand('/task --base')).toBe(TASK_USAGE);
    expect(parseTaskCommand('/task --base --evil title')).toBe(TASK_USAGE);
    expect(parseTaskCommand('/task title --')).toBe(TASK_USAGE);
  });
});
