import { describe, expect, it } from 'vitest';
import type { ToolCallEntry } from '$lib/stores/ai-chat.svelte';
import { callInput, callOutcome, callTarget, callTitle, capLines, changeOf, todosOf } from './tool-call';

const call = (name: string, input: Record<string, unknown>, more: Partial<ToolCallEntry> = {}): ToolCallEntry =>
  ({ id: 't', role: 'tool', name, input, content: '', timestamp: new Date(), state: 'done', size: 0, ...more });

describe('a tool call on one line', () => {
  it.each([
    [call('Read', { file_path: '/w/src/a.ts' }, { fileLines: 1 }), 'src/a.ts', '1 line'],
    [call('Read', { file_path: '/web/a.ts' }, { fileLines: 120 }), '/web/a.ts', '120 lines'],
    [call('Edit', { file_path: '/w/a.ts' }, { change: { path: '/w/a.ts', hunks: [{ lines: [' x', '-a', '+b', '+c'] }] } }), 'a.ts', '+2 −1'],
    [call('Bash', { command: 'npm test\nls' }, { content: 'a\nb\n' }), 'npm test', '2 lines'],
    [call('Bash', { command: 'true' }), 'true', 'no output'],
    [call('Bash', { command: 'false' }, { state: 'failed', content: 'Exit code 1\nx' }), 'false', 'Exit code 1'],
    [call('Grep', { pattern: 'foo', path: '/w/src' }), 'foo in src', ''],
    [call('Bash', { command: 'sleep 1' }, { state: 'running' }), 'sleep 1', ''],
    [call('mcp__x__y', { n: 3, topic: 'boats' }), 'boats', ''],
    [call('ExitPlanMode', { plan: '## **Goal:** a `total`\n\nMore' }), 'Goal: a total', '']
  ])('%#: says what it was on and what came of it', (c, target, outcome) => {
    expect([callTarget(c, '/w'), callOutcome(c)]).toEqual([target, outcome]);
  });

  it('is a subagent\'s name, assignment and report', () => {
    const c = call('Agent', { prompt: 'Look well.' }, { subagent: { name: 'Explore', assignment: 'find it' }, content: '- `Found`.\nMore.' });
    expect([callTitle(c), callTarget(c), callOutcome(c), callInput(c)]).toEqual(['Explore', 'find it', 'Found.', 'Look well.']);
  });

  it('counts a to-do list', () => {
    const c = call('TodoWrite', { todos: [{ content: 'a', status: 'completed' }, { content: 'b', status: 'in_progress' }, { content: 'c', status: 'odd' }] });
    expect(todosOf(c)?.map((t) => t.state)).toEqual(['completed', 'in_progress', 'pending']);
    expect([callTitle(c), callOutcome(c)]).toEqual(['To-do list', '1 of 3 done']);
  });
});

describe('what a call changes', () => {
  it('is the new file of a Write, and each edit of a MultiEdit', () => {
    expect(changeOf('Write', { file_path: '/a', content: 'x\ny\n' })).toEqual({ path: '/a', hunks: [{ lines: ['+x', '+y'] }] });
    expect(changeOf('MultiEdit', { file_path: '/a', edits: [{ old_string: 'a', new_string: 'b' }, { old_string: 'c', new_string: '' }] })?.hunks)
      .toEqual([{ lines: ['-a', '+b'] }, { lines: ['-c'] }]);
    expect(changeOf('Read', { file_path: '/a' })).toBeUndefined();
  });
});

describe('a long text', () => {
  it('is cut by lines and by length, and says how long it is', () => {
    expect(capLines(['a', 'b'], 2, 10)).toBeNull();
    expect(capLines(['a', 'b', 'c'], 2, 10)).toEqual({ shown: ['a', 'b'], total: 3 });
    expect(capLines(['x'.repeat(50)], 2, 10)).toEqual({ shown: ['x'.repeat(10) + '…'], total: 1 });
  });
});
