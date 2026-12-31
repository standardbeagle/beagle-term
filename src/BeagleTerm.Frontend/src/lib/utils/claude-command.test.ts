import { describe, it, expect } from 'vitest';
import { parseClaudeCommand } from './claude-command';

const ID = '11111111-2222-4333-8444-55555555ABCD';

describe('parseClaudeCommand', () => {
  it.each([
    ['/claude', { kind: 'chat' }],
    ['  /claude fix the tests ', { kind: 'chat', prompt: 'fix the tests' }],
    ['/claude ../web fix it', { kind: 'chat', cwd: '../web', prompt: 'fix it' }],
    ['/claude --cwd "a b" fix it', { kind: 'chat', cwd: 'a b', prompt: 'fix it' }],
    ['/claude explain --resume to me', { kind: 'chat', prompt: 'explain --resume to me' }],
    ['/claude - one\n- two', { kind: 'chat', prompt: '- one\n- two' }],
    ['/claude -5 degrees?', { kind: 'chat', prompt: '-5 degrees?' }],
    ['/claude -- --model is what?', { kind: 'chat', prompt: '--model is what?' }],
    ['/claude --', { kind: 'chat' }]
  ])('%j starts a chat', (line, expected) => { expect(parseClaudeCommand(line)).toEqual(expected); });

  it.each([
    ['/claude --resume', { query: '' }],
    ['/claude -r', { query: '' }],
    ['/claude --resume the parser', { query: 'the parser' }],
    [`/claude --resume ${ID}`, { pick: ID.toLowerCase() }],
    [`/claude --resume=${ID}`, { pick: ID.toLowerCase() }],
    ['/claude --continue', { latest: true }],
    ['/claude -c', { latest: true }]
  ])('%j opens an earlier conversation', (line, what) => { expect(parseClaudeCommand(line)).toEqual({ kind: 'resume', what }); });

  it('takes the folder before it', () => {
    expect(parseClaudeCommand('/claude --cwd ~/web --continue')).toEqual({ kind: 'resume', cwd: '~/web', what: { latest: true } });
    expect(parseClaudeCommand('/claude ~/web --resume')).toEqual({ kind: 'resume', cwd: '~/web', what: { query: '' } });
  });

  it.each([
    ['/claude --model opus', '--model'],
    ['/claude -p hello', '-p'],
    ['/claude --resumes', '--resumes'],
    ['/claude --dangerously-skip-permissions fix it', '--dangerously-skip-permissions'],
    ['/claude --resume --fork-session', '--fork-session']
  ])('%j is refused by name', (line, option) => {
    expect(parseClaudeCommand(line)).toEqual({ kind: 'error', message: expect.stringContaining(`does not know the option ${option}.`) });
  });

  it('refuses words after --continue, and a --cwd without a directory', () => {
    expect(parseClaudeCommand('/claude --continue go on')).toMatchObject({ kind: 'error' });
    expect(parseClaudeCommand('/claude --cwd')).toEqual({ kind: 'error', message: '--cwd needs a directory' });
  });

  it('leaves other lines alone', () => {
    for (const line of ['/claudette', 'claude --resume', '/acp claude', '/resume']) expect(parseClaudeCommand(line)).toBeNull();
  });
});
