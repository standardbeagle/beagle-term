import { describe, it, expect } from 'vitest';
import {
  DEFAULT_RESUME_RULES, RESTART_NEEDS_CWD, mergeRules, planRecordedRestart, planRestart, planTileRestart, programName, restartInvocation
} from './process-resume';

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

  it('finds claude behind an env prefix and keeps the environment and flags', () => {
    const line = '/x env CLAUDE_CODE_DISABLE_BG_SHELL_PRESSURE_REAP=1 claude --dangerously-skip-permissions';
    const r = restartInvocation(line, '/home/a/proj', DEFAULT_RESUME_RULES);
    expect(r.command).toBe('env');
    expect(r.args).toEqual(['CLAUDE_CODE_DISABLE_BG_SHELL_PRESSURE_REAP=1', 'claude', '--continue', '--dangerously-skip-permissions']);
    expect(r.cwd).toBe('/home/a/proj');
    expect(r.ruleId).toBe('claude');
  });

  it('finds claude behind bare NAME=value assignments, and leaves a chosen --resume alone', () => {
    expect(restartInvocation('A=1 claude', '/p', DEFAULT_RESUME_RULES).args).toEqual(['claude', '--continue']);
    expect(restartInvocation('env A=1 claude --resume abc', '/p', DEFAULT_RESUME_RULES).args)
      .toEqual(['A=1', 'claude', '--resume', 'abc']);
  });

  it('skips env options that take a value', () => {
    expect(restartInvocation('env -u FOO A=1 claude', '/p', DEFAULT_RESUME_RULES).args)
      .toEqual(['-u', 'FOO', 'A=1', 'claude', '--continue']);
    expect(restartInvocation('env -i opencode', '/p', DEFAULT_RESUME_RULES).args).toEqual(['-i', 'opencode', '--continue']);
  });

  it('ships rules for claude and opencode', () => {
    expect(DEFAULT_RESUME_RULES.map((r) => r.id)).toEqual(['claude', 'opencode']);
  });
});

describe('restart refuses to run anywhere but where the process started', () => {
  it('refuses a command line with no recorded directory, and says why', () => {
    for (const cwd of [undefined, null, '']) {
      expect(planRestart('claude', cwd, DEFAULT_RESUME_RULES)).toEqual({ ok: false, message: RESTART_NEEDS_CWD });
    }
  });

  it('plans a recorded terminal from its spawned argv over its typed line', () => {
    const plan = planRecordedRestart(
      { command: 'cdsp', argv: ['claude', '--dangerously-skip-permissions'], cwd: '/p' }, DEFAULT_RESUME_RULES);
    expect(plan.ok && plan.run.args).toEqual(['--continue', '--dangerously-skip-permissions']);
    expect(plan.ok && plan.run.command).toBe('claude');
  });

  it('plans an argv-less record from its expansion, else as typed, and refuses without a directory', () => {
    const expanded = planRecordedRestart({ command: 'cdsp', cwd: '/p' }, DEFAULT_RESUME_RULES, 'claude --x');
    expect(expanded.ok && [expanded.run.command, ...expanded.run.args]).toEqual(['claude', '--continue', '--x']);
    const typed = planRecordedRestart({ command: 'htop', cwd: '/p' }, DEFAULT_RESUME_RULES, null);
    expect(typed.ok && typed.run.command).toBe('htop');
    expect(planRecordedRestart({ command: 'cdsp', argv: ['claude'] }, DEFAULT_RESUME_RULES))
      .toEqual({ ok: false, message: RESTART_NEEDS_CWD });
  });

  it('keeps a quoted argument of an expanded alias whole', () => {
    // The backend quotes what an alias expands to; a whitespace split broke it in two.
    const plan = planRecordedRestart({ command: 'cc', cwd: '/p' }, DEFAULT_RESUME_RULES,
      "claude --append-system-prompt 'be terse'");
    expect(plan.ok && plan.run.args).toEqual(['--continue', '--append-system-prompt', 'be terse']);
  });

  it('plans a command line with a directory exactly as restartInvocation does', () => {
    const plan = planRestart('claude', '/p', DEFAULT_RESUME_RULES);
    expect(plan).toEqual({ ok: true, run: restartInvocation('claude', '/p', DEFAULT_RESUME_RULES) });
  });

  it('plans a tile from its argv, keeps a quoted argument whole, and applies the resume rule', () => {
    const plan = planTileRestart('env', ['A=1', 'claude', '--append-system-prompt', 'a b'], '/home/a/proj', DEFAULT_RESUME_RULES);
    expect(plan.ok).toBe(true);
    if (plan.ok) {
      expect(plan.run.args).toEqual(['A=1', 'claude', '--continue', '--append-system-prompt', 'a b']);
      expect(plan.run.cwd).toBe('/home/a/proj');
    }
  });

  it('refuses a tile with no directory, and plans a bare shell tile with one', () => {
    expect(planTileRestart('claude', [], undefined, DEFAULT_RESUME_RULES).ok).toBe(false);
    const shell = planTileRestart('', [], '/p', DEFAULT_RESUME_RULES);
    expect(shell.ok && shell.run.command).toBeUndefined();
  });
});
