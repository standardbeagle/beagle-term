import { describe, expect, it } from 'vitest';
import { commandInputTakes } from './command-help-key';

const input = (value: string, inCommandInput = true) =>
  ({ value, closest: (sel: string) => (inCommandInput && sel === '.command-input' ? {} : null) }) as unknown as Element;
const key = (target: unknown, k = 'F1', mods: Partial<KeyboardEvent> = {}) =>
  ({ key: k, ctrlKey: false, altKey: false, shiftKey: false, metaKey: false, target, ...mods }) as KeyboardEvent;

describe('commandInputTakes', () => {
  it('gives F1 to the command input while a PowerShell line is typed', () => {
    expect(commandInputTakes(key(input('Invoke-E2eHelp -Spe')))).toBe(true);
  });

  it('leaves F1 to the keyboard help on an empty line or a slash command', () => {
    expect(commandInputTakes(key(input('')))).toBe(false);
    expect(commandInputTakes(key(input('   ')))).toBe(false);
    expect(commandInputTakes(key(input('/x pwsh')))).toBe(false);
  });

  it('is only plain F1, only in the command input', () => {
    expect(commandInputTakes(key(input('ls'), 'F2'))).toBe(false);
    expect(commandInputTakes(key(input('ls'), 'F1', { ctrlKey: true }))).toBe(false);
    expect(commandInputTakes(key(input('ls', false)))).toBe(false);
    expect(commandInputTakes(key(null))).toBe(false);
  });

  it('gives Ctrl+Shift+F to a typed command line, for the form, and else to the dock', () => {
    const chord = { ctrlKey: true, shiftKey: true };
    expect(commandInputTakes(key(input('Get-ChildItem'), 'F', chord))).toBe(true);
    expect(commandInputTakes(key(input(''), 'F', chord))).toBe(false);
    expect(commandInputTakes(key(input('ls', false), 'F', chord))).toBe(false);
    expect(commandInputTakes(key(input('ls'), 'f', { ctrlKey: true }))).toBe(false);
    expect(commandInputTakes(key(input('ls'), 'F', { ...chord, altKey: true }))).toBe(false);
  });
});
