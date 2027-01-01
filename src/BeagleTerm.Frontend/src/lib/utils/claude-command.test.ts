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
    ['/claude -p hello', '-p'],
    ['/claude --resumes', '--resumes'],
    ['/claude --dangerously-skip-permissions fix it', '--dangerously-skip-permissions'],
    ['/claude --resume --fork-session', '--fork-session']
  ])('%j is refused by name', (line, option) => {
    expect(parseClaudeCommand(line)).toEqual({ kind: 'error', message: expect.stringContaining(`does not know the option ${option}.`) });
  });

  it.each([
    ['/claude --model opus fix it', { kind: 'chat', args: ['--model', 'opus'], prompt: 'fix it' }],
    ['/claude --effort=high --permission-mode plan', { kind: 'chat', args: ['--effort', 'high', '--permission-mode', 'plan'] }],
    ['/claude --add-dir ../lib --add-dir "a b" ~/web fix it', { kind: 'chat', cwd: '~/web', addDirs: ['../lib', 'a b'], prompt: 'fix it' }],
    ['/claude ~/web --model claude-opus-4-1[1m] --continue', { kind: 'resume', cwd: '~/web', args: ['--model', 'claude-opus-4-1[1m]'], what: { latest: true } }],
    ['/claude --effort low --resume parser', { kind: 'resume', args: ['--effort', 'low'], what: { query: 'parser' } }],
    ['/claude --model opus -- --effort?', { kind: 'chat', args: ['--model', 'opus'], prompt: '--effort?' }],
    ['/claude explain --model to me', { kind: 'chat', prompt: 'explain --model to me' }]
  ])('%j starts Claude that way', (line, expected) => { expect(parseClaudeCommand(line)).toEqual(expected); });

  it.each([
    ['/claude --model', '--model needs the name of a model'],
    ['/claude --model --effort high', '--model needs the name of a model'],
    ['/claude --effort huge', '--effort needs one of low, medium, high, xhigh, max'],
    ['/claude --permission-mode yolo', '--permission-mode needs one of default, acceptEdits, plan, auto, dontAsk, bypassPermissions, manual'],
    ['/claude --add-dir', '--add-dir needs a directory'],
    ['/claude --add-dir "a b', '--add-dir: unclosed "'],
    ['/claude --model opus --model sonnet', '--model is there twice']
  ])('%j says what is wrong with it', (line, message) => { expect(parseClaudeCommand(line)).toEqual({ kind: 'error', message }); });

  it('says where a start option goes, not that it is unknown', () => {
    expect(parseClaudeCommand('/claude --resume --model opus')).toEqual({ kind: 'error', message: expect.stringContaining('--model goes before --resume') });
  });

  it('refuses words after --continue, and a --cwd without a directory', () => {
    expect(parseClaudeCommand('/claude --continue go on')).toMatchObject({ kind: 'error' });
    expect(parseClaudeCommand('/claude --cwd')).toEqual({ kind: 'error', message: '--cwd needs a directory' });
  });

  it('leaves other lines alone', () => {
    for (const line of ['/claudette', 'claude --resume', '/acp claude', '/resume']) expect(parseClaudeCommand(line)).toBeNull();
  });
});
