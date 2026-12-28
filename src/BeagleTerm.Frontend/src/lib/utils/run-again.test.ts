import { describe, it, expect } from 'vitest';
import { pressRunsAgain } from './run-again';

const rec = (...argv: string[]) => ({ command: argv.join(' '), argv });
const none = { back: 'none', why: 'not-run-again' } as const;

describe('whether the button runs a command a second time', () => {
  it('goes by what the server said it is', () => {
    expect(pressRunsAgain({ back: 'asked', why: 'x' }, rec('pwsh'))).toBe(true);
    expect(pressRunsAgain({ back: 'shell', why: 'x' }, rec('npm', 'test'))).toBe(false);
    expect(pressRunsAgain({ back: 'conversation', why: 'x' }, rec('claude', '-p', 'do it'))).toBe(false);
    expect(pressRunsAgain({ back: 'none', why: 'conversation-unknown' }, rec('claude', 'do it'))).toBe(false);
    expect(pressRunsAgain({ back: 'none', why: 'conversation-unknown' }, rec('./review.sh'))).toBe(true);
  });

  it('with nothing coming back, or no answer, the recorded line says it', () => {
    for (const decision of [none, undefined]) {
      expect(pressRunsAgain(decision, rec('npm', 'run', 'build'))).toBe(true);
      expect(pressRunsAgain(decision, rec('htop'))).toBe(true);
      expect(pressRunsAgain(decision, rec('bash', 'deploy.sh'))).toBe(true);
      expect(pressRunsAgain(decision, rec('pwsh', '-NoLogo'))).toBe(false);
      expect(pressRunsAgain(decision, rec('/usr/bin/bash'))).toBe(false);
    }
  });

  it('reads a line typed in a tab without its /x', () => {
    expect(pressRunsAgain(none, { command: '/x npm run build' })).toBe(true);
    expect(pressRunsAgain(none, { command: '/x pwsh -NoLogo' })).toBe(false);
  });

  it('an agent whose press goes on with its conversation does not run again; a one-shot prompt does', () => {
    expect(pressRunsAgain(none, rec('claude'))).toBe(false);
    expect(pressRunsAgain(none, rec('claude', '-p', 'write the notes'))).toBe(true);
    expect(pressRunsAgain(none, rec('claude', '--print', 'write the notes'))).toBe(true);
  });

  it('promises nothing about a terminal with no recorded line', () => {
    expect(pressRunsAgain(none, { command: '' })).toBe(false);
  });
});
