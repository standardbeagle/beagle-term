import { describe, expect, it } from 'vitest';
import type { CommandHelpAtCursor, ParameterHelp } from '$lib/types/command-help';
import {
  countBareWords, likelySet, parameterHints, shouldAutoStartTour, tipAt, TIPS, typedParameters, withParameter,
} from './assist-model';

function param(name: string, extra: Partial<ParameterHelp> = {}): ParameterHelp {
  return { name, type: 'String', mandatory: false, position: null, valueFromPipeline: false, isSwitch: false, aliases: [], ...extra } as ParameterHelp;
}

const help = {
  command: {
    name: 'Invoke-Probe',
    parameterSets: [
      { name: 'ByName', isDefault: true, parameters: [param('Name', { mandatory: true, position: 0 }), param('Count', { type: 'Int32' }), param('Force', { isSwitch: true, type: 'SwitchParameter' })] },
      { name: 'ById', isDefault: false, parameters: [param('Id', { mandatory: true, type: 'Int32' }), param('Count', { type: 'Int32' })] },
    ],
  },
  positionalIndex: null,
} as unknown as CommandHelpAtCursor;

describe('parameter hints', () => {
  it('lists what the command still needs first', () => {
    const hints = parameterHints(help, 'Invoke-Probe ');
    expect(hints[0]).toMatchObject({ name: 'Name', mandatory: true });
    expect(hints.map(h => h.name)).toEqual(['Name', 'Count', 'Force']);
  });

  it('counts a bare word as the positional parameter it fills', () => {
    expect(parameterHints(help, 'Invoke-Probe world').map(h => h.name)).toEqual(['Count', 'Force']);
  });

  it('does not count a parameter value as a bare word, but does after a switch', () => {
    const set = help.command!.parameterSets[0];
    expect(countBareWords(set, 'Invoke-Probe -Count 3')).toBe(0);
    expect(countBareWords(set, 'Invoke-Probe -Force world')).toBe(1);
    expect(countBareWords(set, 'Invoke-Probe -Count:3 world')).toBe(1);
  });

  it('follows the set the typed parameters point at', () => {
    expect(typedParameters('Invoke-Probe -Id 3 -count:2')).toEqual(['id', 'count']);
    expect(likelySet(help.command!.parameterSets, ['id'])?.name).toBe('ById');
    expect(parameterHints(help, 'Invoke-Probe -Id 3')).toEqual([{ name: 'Count', type: 'Int32', mandatory: false, isSwitch: false }]);
  });

  it('is empty with no help', () => {
    expect(parameterHints(null, 'x')).toEqual([]);
  });

  it('adds a parameter to the end of the line', () => {
    expect(withParameter('Get-Item  ', 'Path')).toBe('Get-Item -Path ');
    expect(withParameter('', 'Path')).toBe('-Path ');
  });
});

describe('tips and tour', () => {
  it('cycles tips in both directions', () => {
    expect(tipAt(0)).toBe(TIPS[0]);
    expect(tipAt(TIPS.length)).toBe(TIPS[0]);
    expect(tipAt(-1)).toBe(TIPS[TIPS.length - 1]);
  });

  it('one tip says where Settings and Exit are', () => {
    expect(TIPS.some((t) => t.includes('Settings') && t.includes('Ctrl+,') && t.includes('Exit'))).toBe(true);
  });

  it('opens the tour by itself only once, when on, loaded, and not automated', () => {
    const base = { enabled: true, seen: false, loaded: true, automated: false };
    expect(shouldAutoStartTour(base)).toBe(true);
    expect(shouldAutoStartTour({ ...base, seen: true })).toBe(false);
    expect(shouldAutoStartTour({ ...base, enabled: false })).toBe(false);
    expect(shouldAutoStartTour({ ...base, loaded: false })).toBe(false);
    expect(shouldAutoStartTour({ ...base, automated: true })).toBe(false);
  });
});
