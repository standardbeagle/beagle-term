import { describe, expect, it } from 'vitest';
import { commandInputTakesF1 } from './command-help-key';

const input = (value: string, inCommandInput = true) =>
  ({ value, closest: (sel: string) => (inCommandInput && sel === '.command-input' ? {} : null) }) as unknown as Element;
const key = (target: unknown, k = 'F1', mods: Partial<KeyboardEvent> = {}) =>
  ({ key: k, ctrlKey: false, altKey: false, shiftKey: false, metaKey: false, target, ...mods }) as KeyboardEvent;

describe('commandInputTakesF1', () => {
  it('gives F1 to the command input while a PowerShell line is typed', () => {
    expect(commandInputTakesF1(key(input('Invoke-E2eHelp -Spe')))).toBe(true);
  });

  it('leaves F1 to the keyboard help on an empty line or a slash command', () => {
    expect(commandInputTakesF1(key(input('')))).toBe(false);
    expect(commandInputTakesF1(key(input('   ')))).toBe(false);
    expect(commandInputTakesF1(key(input('/x pwsh')))).toBe(false);
  });

  it('is only plain F1, only in the command input', () => {
    expect(commandInputTakesF1(key(input('ls'), 'F2'))).toBe(false);
    expect(commandInputTakesF1(key(input('ls'), 'F1', { ctrlKey: true }))).toBe(false);
    expect(commandInputTakesF1(key(input('ls', false)))).toBe(false);
    expect(commandInputTakesF1(key(null))).toBe(false);
  });
});
