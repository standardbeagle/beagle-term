import { describe, expect, it } from 'vitest';
import { shortCommand, terminalLabel } from './terminal-label';

const CLAUDE = 'claude --dangerously-skip-permissions';

describe('terminalLabel', () => {
  it("leads with the session's title or the user's name, the project beside it", () => {
    expect(terminalLabel({ name: 'Fix the login test', nameSource: 'title', commandLine: CLAUDE, agent: 'claude', project: 'storefront' }))
      .toEqual({ title: 'Fix the login test', project: 'storefront', detail: CLAUDE });
    expect(terminalLabel({ name: 'WP rebuild', nameSource: 'user', commandLine: 'cdsp', agent: 'claude', project: 'hosting' }).title).toBe('WP rebuild');
  });

  it('is the agent, with its project apart, when the session has no title', () => {
    expect(terminalLabel({ name: 'Claude Code · ledger', nameSource: 'agent', commandLine: CLAUDE, agent: 'claude', project: 'ledger' }))
      .toEqual({ title: 'Claude Code', project: 'ledger', detail: CLAUDE });
  });

  it('never shows options: not of a command the daemon named, nor of one it has said nothing about', () => {
    expect(terminalLabel({ name: 'ai-usage --open', nameSource: 'command', commandLine: 'ai-usage --open' }).title).toBe('ai-usage');
    expect(terminalLabel({ fallback: `${CLAUDE} -c` })).toEqual({ title: 'Claude Code', project: null, detail: `${CLAUDE} -c` });
    expect(terminalLabel({ fallback: `/x ${CLAUDE}` }).title).toBe('Claude Code');
    expect(terminalLabel({ fallback: `agy -c ${CLAUDE.split(' ')[1]}` }).title).toBe('Antigravity');
  });

  it('keeps the words that say which command it is', () => {
    expect(shortCommand('npm run dev')).toBe('npm run dev');
    expect(shortCommand('/usr/bin/cargo build --release -p x')).toBe('cargo build');
    expect(shortCommand('python3 -m http.server 8000')).toBe('python3');
    expect(shortCommand('bash ./deploy.sh staging')).toBe('bash ./deploy.sh staging');
    expect(shortCommand('C:\\Program Files\\Tools\\worker.exe sync --watch')).toBe('worker sync');
    expect(shortCommand('C:/Program Files/Tools/worker.exe sync --watch')).toBe('worker sync');
    expect(shortCommand('/mnt/c/Program Files/Tools/worker.exe --watch')).toBe('worker');
    expect(shortCommand('/usr/bin/python3 /srv/app/run.sh')).toBe('python3 /srv/app/run.sh');
    expect(shortCommand('"C:\\a b\\worker.exe" --watch')).toBe('worker');
  });

  it('does not repeat a project that is the title, and always says something', () => {
    expect(terminalLabel({ name: 'ledger', nameSource: 'user', project: 'ledger', commandLine: 'bash' }).project).toBeNull();
    expect(terminalLabel({}).title).toBe('terminal');
  });
});
