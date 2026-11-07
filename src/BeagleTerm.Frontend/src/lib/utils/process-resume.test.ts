import { describe, it, expect } from 'vitest';
import { DEFAULT_RESUME_RULES, mergeRules, programName, restartInvocation } from './process-resume';

const rules = mergeRules(undefined);

describe('restartInvocation', () => {
  it('spawns in the recorded directory, not the fresh session\'s', () => {
    const r = restartInvocation('/x htop', '/home/u/proj', rules);
    expect(r.cwd).toBe('/home/u/proj');
    expect(r.command).toBe('htop');
    expect(r.ruleId).toBeUndefined();
  });

  it('leaves the directory undefined when none was recorded', () => {
    expect(restartInvocation('htop', null, rules).cwd).toBeUndefined();
    expect(restartInvocation('htop', '', rules).cwd).toBeUndefined();
  });

  it('resumes claude with --continue, keeping its other arguments', () => {
    const r = restartInvocation('/x claude --model opus', '/srv/app', rules);
    expect(r).toMatchObject({ command: 'claude', args: ['--continue', '--model', 'opus'], cwd: '/srv/app', ruleId: 'claude' });
    expect(r.label).toBe('claude --continue --model opus');
  });

  it('does not add --continue when the user already chose a conversation', () => {
    const r = restartInvocation('claude --resume abc123', '/srv/app', rules);
    expect(r.args).toEqual(['--resume', 'abc123']);
    expect(r.cwd).toBe('/srv/app');
  });

  it('matches the program, not the path or extension', () => {
    expect(restartInvocation('/usr/local/bin/opencode', '/p', rules).args).toEqual(['--continue']);
    expect(programName('C:\\tools\\Claude.EXE')).toBe('claude');
  });

  it('applies a user rule, and lets it replace a built-in by id', () => {
    const merged = mergeRules([
      { id: 'claude', match: 'claude', resume: '{command} --resume latest {args}' },
      { id: 'nvim', match: 'n*im', resume: '{command} -S Session.vim {args}' },
    ]);
    expect(restartInvocation('claude', '/p', merged).args).toEqual(['--resume', 'latest']);
    expect(restartInvocation('nvim notes.md', '/p', merged).args).toEqual(['-S', 'Session.vim', 'notes.md']);
  });

  it('a disabled rule is ignored', () => {
    const merged = mergeRules([{ id: 'claude', match: 'claude', resume: '{command} --continue', enabled: false }]);
    expect(restartInvocation('claude', '/p', merged).args).toEqual([]);
  });

  it('ships rules for claude and opencode', () => {
    expect(DEFAULT_RESUME_RULES.map((r) => r.id)).toEqual(['claude', 'opencode']);
  });
});
