import { describe, expect, it } from 'vitest';
import { briefInArgs, splitBrief } from './project-brief';
import { parseTalkChoice, parseTalkLaunch, parseTalkOptions, startable } from './project-talk';

const BRIEF = '[Project brief 2026-12-27T14:05:00-06:00]\nOpen goals: None.\n- After\n[End of project brief]';

describe('the project brief', () => {
  it('is found at the end of a first prompt, with what the user asked before it', () => {
    expect(splitBrief(`Plan work on web.\n\n${BRIEF}`)).toEqual({
      before: 'Plan work on web.', brief: { at: Date.parse('2026-12-27T20:05:00Z'), body: 'Open goals: None.\n- After' }
    });
  });

  it('is read the same from a Windows command line, which holds no line break', () => {
    expect(briefInArgs(['--append-system-prompt', BRIEF.replace(/\n/g, '  '), 'Plan work'])?.body).toBe('Open goals: None.\n- After');
    expect(briefInArgs(undefined)).toBeNull();
  });

  it('hides nothing of a message that only speaks of one', () => {
    expect(splitBrief('What is [Project brief x]?')).toBeNull();
    expect(splitBrief(`${BRIEF}\nand one more thing`)).toBeNull();
  });
});

describe('a talk choice', () => {
  const options = parseTalkOptions({ folder: '/w', agents: [
    { way: 'terminal', agent: 'agy', name: 'Antigravity', missing: null, models: ['m-high'], efforts: ['high'], effortInModel: true },
    { way: 'chat', agent: 'claude', name: 'Claude', missing: 'Claude is not installed on this host', models: ['opus'], efforts: [] },
    { way: 'elsewhere', agent: 'x' }, null
  ] })!;

  it('keeps what the host can start, and leaves a model it does not know to the program', () => {
    expect(options.agents).toHaveLength(2);
    expect(startable(options, { way: 'terminal', agent: 'agy', model: 'gone', effort: 'high' })).toEqual({ way: 'terminal', agent: 'agy', model: null, effort: 'high' });
    expect(startable(options, { way: 'terminal', agent: 'agy', model: 'm-high', effort: 'high' })?.effort).toBeNull();
    expect(startable(options, { way: 'chat', agent: 'claude', model: 'opus', effort: null })).toBeNull();
  });

  it('reads no broken choice or launch', () => {
    expect(parseTalkChoice('{')).toBeNull();
    expect(parseTalkChoice('{"way":"tv","agent":"claude"}')).toBeNull();
    expect(parseTalkLaunch({ kind: 'pty', cwd: '/w', args: [] })).toBeNull();
    expect(parseTalkLaunch({ kind: 'claude', cwd: '/w', args: ['a'], prompt: 'p', name: 'n' })).toMatchObject({ kind: 'claude', command: null, args: ['a'] });
  });
});
