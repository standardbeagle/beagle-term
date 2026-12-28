import { describe, it, expect } from 'vitest';
import {
  DEFAULT_RESUME_RULES, RESTART_NEEDS_CWD, hasOption, mergeRules, planRecordedRestart, planRestart, planTileRestart, programIndex,
  programName, restartInvocation, backgroundSessionIn, attachToBackgroundSession, claudeSessionIdIn, recordArgv,
  lostSessionAction, parseContinuable, parseResumable, resumeLabel, returnsBy
} from './process-resume';

describe('OSC 7577: Resume vs Restart on a terminal lost to a daemon restart', () => {
  const cmd = { argv: ['nvim', '-S', '/work/s.vim'], cwd: '/src' };
  const restart = () => ({ ok: true as const });
  const resume = () => ({ ok: true as const });

  it('offers Resume when the daemon recorded a resume command and the reporter can run it', () => {
    expect(lostSessionAction({ reason: 'daemon-restarted', restart, resume, resumeCommand: () => cmd }, 'p-1')).toBe('resume');
  });

  it('offers Restart, exactly as before, when nothing was recorded for this session', () => {
    expect(lostSessionAction({ reason: 'daemon-restarted', restart, resume, resumeCommand: () => undefined }, 'p-1')).toBe('restart');
    expect(lostSessionAction({ reason: 'daemon-restarted', restart }, 'p-1')).toBe('restart');
    // A command for ANOTHER session of the same report is not this one's.
    const forP2 = (id: string) => (id === 'p-2' ? cmd : undefined);
    expect(lostSessionAction({ reason: 'daemon-restarted', restart, resume, resumeCommand: forP2 }, 'p-1')).toBe('restart');
    expect(lostSessionAction({ reason: 'daemon-restarted', restart, resume, resumeCommand: forP2 }, 'p-2')).toBe('resume');
  });

  it('offers Restart when a command is recorded but the reporter cannot run it', () => {
    expect(lostSessionAction({ reason: 'daemon-restarted', restart, resumeCommand: () => cmd }, 'p-1')).toBe('restart');
  });

  it('offers nothing for other reasons, or with neither action', () => {
    expect(lostSessionAction({ reason: 'unverified', restart, resume, resumeCommand: () => cmd }, 'p-1')).toBeNull();
    expect(lostSessionAction({ reason: 'held-elsewhere', restart }, 'p-1')).toBeNull();
    expect(lostSessionAction({ reason: 'daemon-restarted' }, 'p-1')).toBeNull();
    expect(lostSessionAction(undefined, 'p-1')).toBeNull();
  });

  it("reads the daemon's resumable answer, dropping what it cannot run", () => {
    expect(parseResumable({
      a: { argv: ['nvim', ''], cwd: '/src' },
      b: { argv: ['htop'] },
      c: { argv: [] },
      d: { argv: ['', 'x'] },
      e: { argv: ['x', 3] },
      f: 'nope',
      g: { argv: ['y'], cwd: '' }
    })).toEqual({ a: { argv: ['nvim', ''], cwd: '/src' }, b: { argv: ['htop'] }, g: { argv: ['y'] } });
    expect(parseResumable(undefined)).toEqual({});
    expect(parseResumable(['x'])).toEqual({});
  });

  it('names the argv as it will run, quoting what would read ambiguously', () => {
    expect(resumeLabel({ argv: ['nvim', '-S', 'a b.vim', ''] })).toBe('nvim -S "a b.vim" ""');
  });
});

describe('claudeSessionIdIn names a conversation only when the argv does', () => {
  const id = '3de68b43-0f5c-4a3e-9d2b-0123456789ab';

  it('reads --resume, -r, --resume=, --session-id and attach', () => {
    expect(claudeSessionIdIn(['claude', '--resume', id])).toBe(id);
    expect(claudeSessionIdIn(['claude', '--dangerously-skip-permissions', '-r', id])).toBe(id);
    expect(claudeSessionIdIn(['claude', `--resume=${id}`])).toBe(id);
    expect(claudeSessionIdIn(['claude', '--session-id', id])).toBe(id);
    expect(claudeSessionIdIn(['env', 'X=1', 'nohup', '/usr/bin/claude', 'attach', id])).toBe(id);
  });

  it('is null for --continue, a bare claude, a non-uuid, an operand, or another program', () => {
    expect(claudeSessionIdIn(['claude', '--continue', '--dangerously-skip-permissions'])).toBeNull();
    expect(claudeSessionIdIn(['claude'])).toBeNull();
    expect(claudeSessionIdIn(['claude', '--resume'])).toBeNull();
    expect(claudeSessionIdIn(['claude', '--resume', '../../etc/passwd'])).toBeNull();
    expect(claudeSessionIdIn(['claude', '--', '--resume', id])).toBeNull();
    expect(claudeSessionIdIn(['opencode', '--resume', id])).toBeNull();
  });

  it('reads a record by its argv, else by its typed line', () => {
    expect(recordArgv({ command: '/x claude -r ' + id })).toEqual(['claude', '-r', id]);
    expect(recordArgv({ command: 'cdsp', argv: ['claude', '-c'] })).toEqual(['claude', '-c']);
  });
});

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

  it('resumes agy with --continue in its directory, keeping its flags', () => {
    const r = restartInvocation('/x agy --dangerously-skip-permissions', '/srv/app', DEFAULT_RESUME_RULES);
    expect(r).toMatchObject({ command: 'agy', args: ['--continue', '--dangerously-skip-permissions'], cwd: '/srv/app', ruleId: 'agy' });
  });

  it('leaves an agy that named its conversation, a one-shot, or an initial prompt as it was', () => {
    expect(restartInvocation('agy --conversation=abc', '/p', DEFAULT_RESUME_RULES).args).toEqual(['--conversation=abc']);
    expect(restartInvocation('agy -c', '/p', DEFAULT_RESUME_RULES).args).toEqual(['-c']);
    expect(restartInvocation('agy -r abc', '/p', DEFAULT_RESUME_RULES).args).toEqual(['-r', 'abc']);
    expect(restartInvocation('agy -p hi', '/p', DEFAULT_RESUME_RULES).args).toEqual(['-p', 'hi']);
    expect(restartInvocation('agy -i "fix the build"', '/p', DEFAULT_RESUME_RULES).args).toEqual(['-i', 'fix the build']);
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

  it('ships rules for claude, opencode and agy', () => {
    expect(DEFAULT_RESUME_RULES.map((r) => r.id)).toEqual(['claude', 'opencode', 'agy']);
  });
});

describe('a chosen option is recognised the way an option parser reads it', () => {
  const args = (line: string) => restartInvocation(line, '/p', DEFAULT_RESUME_RULES).args;

  it.each([
    ['claude --resume=abc123', ['--resume=abc123']],
    ['claude --continue=yes', ['--continue=yes']],
    ['claude -vc', ['-vc']],
    ['claude -rabc', ['-rabc']],
    ['opencode --session=ses_1', ['--session=ses_1']],
    ['opencode --prompt=hi', ['--prompt=hi']],
  ])('%s is left alone', (line, expected) => {
    expect(args(line)).toEqual(expected);
  });

  it('a claude one-shot (-p / --print) gets no --continue', () => {
    expect(args('claude -p "what is 2+2"')).toEqual(['-p', 'what is 2+2']);
    expect(args('claude --print hi')).toEqual(['--print', 'hi']);
    expect(args('env A=1 claude -p hi')).toEqual(['A=1', 'claude', '-p', 'hi']);
  });

  it('a longer option that merely starts the same is not the option', () => {
    expect(args('claude --resume-later')).toEqual(['--continue', '--resume-later']);
    expect(args('claude --model opus')).toEqual(['--continue', '--model', 'opus']);
  });

  it('words after -- are operands, not options', () => {
    expect(args('claude -- -c')).toEqual(['--continue', '--', '-c']);
    expect(hasOption(['--', '-c'], '-c')).toBe(false);
  });
});

describe('programIndex sees the program behind what runs it', () => {
  it.each([
    [['claude'], 0],
    [['A=1', 'claude'], 1],
    [['A=', 'claude'], 1],
    [['nohup', 'claude'], 1],
    [['nohup', '--', 'claude'], 2],
    [['exec', 'claude'], 1],
    [['exec', '-cl', '-a', 'name', 'claude'], 4],
    [['command', 'claude'], 1],
    [['command', '-p', 'claude'], 2],
    [['time', 'claude'], 1],
    [['time', '-p', 'claude'], 2],
    [['time', '-f', '%e', '-o', 'out', 'claude'], 5],
    [['time', '--format=%e', 'claude'], 2],
    [['nice', 'claude'], 1],
    [['nice', '-n', '5', 'claude'], 3],
    [['nice', '-n5', 'claude'], 2],
    [['nice', '-10', 'claude'], 2],
    [['nice', '--adjustment=5', 'claude'], 2],
    [['nice', '--adjustment', '5', 'claude'], 3],
    [['env', 'claude'], 1],
    [['env', 'A=1', 'B=', 'claude'], 3],
    [['env', '-i', 'claude'], 2],
    [['env', '-', 'A=1', 'claude'], 3],
    [['env', '-0', '-v', 'claude'], 3],
    [['env', '-u', 'FOO', 'claude'], 3],
    [['env', '-uFOO', 'claude'], 2],
    [['env', '-iu', 'FOO', 'claude'], 3],
    [['env', '--unset=FOO', 'claude'], 2],
    [['env', '--unset', 'FOO', 'claude'], 3],
    [['env', '-C', '/x', 'claude'], 3],
    [['env', '--chdir=/x', 'claude'], 2],
    [['env', '--', 'A=1', 'claude'], 3],
    [['/usr/bin/env', 'A=1', '/usr/bin/nohup', 'nice', '-n', '5', 'claude'], 6],
    [['A=1', 'env', 'B=2', 'nohup', 'claude'], 4],
  ])('%j -> %i', (parts, at) => {
    expect(programIndex(parts)).toBe(at);
  });

  it.each([
    [[]],
    [['env']],
    [['env', 'A=1']],
    [['A=1']],
    [['nohup']],
    [['nice', '-n', '5']],
    [['command', '-v', 'claude']],
    [['command', '-pV', 'claude']],
    [['env', '-S', 'claude --x']],
    [['env', '--split-string=claude --x']],
    [['env', '-iS', 'claude']],
  ])('%j runs no program to find', (parts) => {
    expect(programIndex(parts)).toBe(-1);
  });

  it('keeps the whole prefix on a restart and resumes the program behind it', () => {
    const r = restartInvocation('nice -n 5 nohup claude --model opus', '/p', DEFAULT_RESUME_RULES);
    expect([r.command, ...r.args]).toEqual(['nice', '-n', '5', 'nohup', 'claude', '--continue', '--model', 'opus']);
    expect(r.ruleId).toBe('claude');
  });

  it('a line whose program cannot be found is run as recorded', () => {
    const r = restartInvocation('command -v claude', '/p', DEFAULT_RESUME_RULES);
    expect([r.command, ...r.args]).toEqual(['command', '-v', 'claude']);
    expect(r.ruleId).toBeUndefined();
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

  it('plans an argv-less record from its host launch, else as typed, and refuses without a directory', () => {
    const expanded = planRecordedRestart({ command: 'cdsp', cwd: '/p' }, DEFAULT_RESUME_RULES, ['claude', '--x']);
    expect(expanded.ok && [expanded.run.command, ...expanded.run.args]).toEqual(['claude', '--continue', '--x']);
    const typed = planRecordedRestart({ command: 'htop', cwd: '/p' }, DEFAULT_RESUME_RULES, null);
    expect(typed.ok && typed.run.command).toBe('htop');
    expect(planRecordedRestart({ command: 'cdsp', argv: ['claude'] }, DEFAULT_RESUME_RULES))
      .toEqual({ ok: false, message: RESTART_NEEDS_CWD });
  });

  it('keeps an argument of the host launch whole', () => {
    // The host answers with argv; nothing re-splits it.
    const plan = planRecordedRestart({ command: 'cc', cwd: '/p' }, DEFAULT_RESUME_RULES,
      ['claude', '--append-system-prompt', 'be terse']);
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

describe('backgroundSessionIn / attachToBackgroundSession', () => {
  it('reads the session id from the refusal, wrapped or not', () => {
    const id = '3de68b43-664c-4b0e-80af-9994c068dc20';
    expect(backgroundSessionIn(`Your most recent conversation is running in the background (session ${id}). Use \`claude agents\`…`)).toBe(id);
    expect(backgroundSessionIn(`…is running in the\nbackground (session\n${id}).`)).toBe(id);
    expect(backgroundSessionIn('No conversation found to continue')).toBeNull();
  });

  it('attaches with the same program, prefix and directory, dropping the session options', () => {
    const run = { label: '', command: 'nohup', args: ['/usr/bin/claude', '--continue', '--model', 'opus'], cwd: '/w', ruleId: 'claude' };
    expect(attachToBackgroundSession(run, 'abc')).toEqual({
      label: 'nohup /usr/bin/claude attach abc', command: 'nohup', args: ['/usr/bin/claude', 'attach', 'abc'], cwd: '/w', ruleId: 'claude'
    });
    expect(attachToBackgroundSession({ ...run, command: 'opencode', args: ['--continue'] }, 'abc')).toBeNull();
  });
});

describe('what comes back by itself after the session server went', () => {
  const wire = (back?: unknown, restart = true) => ({ restart, continue: false, why: 'w', ...(back === undefined ? {} : { back }) });
  const read = (value: object) => parseContinuable({ p: value }).p;

  it.each([
    ['shell', 'restart'], ['asked', 'restart'], ['conversation', 'conversation'], ['none', null]
  ])('%s: %s', (back, by) => {
    expect(read(wire(back)).back).toBe(back);
    expect(returnsBy(read(wire(back)))).toBe(by);
    // Whatever it is, a server that says no means no.
    expect(returnsBy(read(wire(back, false)))).toBeNull();
  });

  it.each([undefined, null, 'somehow', true, { kind: 'shell' }])('nothing does when the server does not say what that means (%s)', (back) => {
    expect(read(wire(back)).back).toBeUndefined();
    expect(returnsBy(read(wire(back)))).toBeNull();
  });

  it('nothing does without a decision', () => {
    expect(returnsBy(undefined)).toBeNull();
    expect(returnsBy(null)).toBeNull();
  });

  it('one brought back by itself runs as recorded: a resume rule is for a press', () => {
    const rec = { command: 'opencode --model x', argv: ['opencode', '--model', 'x'], cwd: '/w' };
    const pressed = planRecordedRestart(rec, DEFAULT_RESUME_RULES);
    const byItself = planRecordedRestart({ ...rec, byItself: true }, []);
    expect(pressed.ok && pressed.run.args).toContain('--continue');
    expect(byItself.ok && byItself.run.args).toEqual(['--model', 'x']);
  });
});
