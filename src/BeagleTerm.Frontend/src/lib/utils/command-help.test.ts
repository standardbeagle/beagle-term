import { describe, it, expect } from 'vitest';
import type { CommandHelpAtCursor, CommandHelpInfo, ParameterHelp } from '$lib/types/command-help';
import {
  currentParameter,
  orderedSets,
  parameterSignature,
  sameHelp,
  syntaxSegments,
} from './command-help';

function param(name: string, extra: Partial<ParameterHelp> = {}): ParameterHelp {
  return {
    name, type: 'string', mandatory: false, position: null, valueFromPipeline: false,
    isSwitch: false, aliases: [], validValues: null, description: null, ...extra,
  };
}

const gci: CommandHelpInfo = {
  name: 'Get-ChildItem', commandType: 'Cmdlet', module: 'Microsoft.PowerShell.Management', aliasOf: null,
  synopsis: null, description: null, path: null, hasCommonParameters: true,
  parameterSets: [
    {
      name: 'Items', isDefault: true,
      syntax: 'Get-ChildItem [[-Path] <string[]>] [[-Filter] <string>] [-Recurse] [<CommonParameters>]',
      parameters: [
        param('Path', { type: 'string[]', position: 0 }),
        param('Filter', { position: 1 }),
        param('Recurse', { type: 'switch', isSwitch: true }),
      ],
    },
    {
      name: 'LiteralItems', isDefault: false,
      syntax: 'Get-ChildItem -LiteralPath <string[]> [-Recurse] [<CommonParameters>]',
      parameters: [
        param('LiteralPath', { type: 'string[]', mandatory: true }),
        param('Recurse', { type: 'switch', isSwitch: true }),
      ],
    },
  ],
};

const at = (extra: Partial<CommandHelpAtCursor>): CommandHelpAtCursor =>
  ({ command: gci, activeParameter: null, positionalIndex: null, ...extra });

describe('orderedSets', () => {
  it('puts the default set first with nothing current', () => {
    expect(orderedSets(gci, null).map((s) => s.name)).toEqual(['Items', 'LiteralItems']);
  });

  it('puts the set that has the current parameter first', () => {
    expect(orderedSets(gci, 'LiteralPath').map((s) => s.name)).toEqual(['LiteralItems', 'Items']);
  });

  it('keeps the default first when both sets have the parameter', () => {
    expect(orderedSets(gci, 'recurse').map((s) => s.name)).toEqual(['Items', 'LiteralItems']);
  });
});

describe('currentParameter', () => {
  it('finds a named parameter in any set, case-insensitively', () => {
    expect(currentParameter(at({ activeParameter: 'literalpath' }))?.name).toBe('LiteralPath');
  });

  it('maps a bare word to the Nth positional of the default set', () => {
    expect(currentParameter(at({ positionalIndex: 0 }))?.name).toBe('Path');
    expect(currentParameter(at({ positionalIndex: 1 }))?.name).toBe('Filter');
    expect(currentParameter(at({ positionalIndex: 2 }))).toBeNull();
  });

  it('counts positionals by order, not by their position number', () => {
    const gapped: CommandHelpInfo = {
      ...gci,
      parameterSets: [{ ...gci.parameterSets[0], parameters: [param('A', { position: 0 }), param('B', { position: 5 })] }],
    };
    expect(currentParameter({ command: gapped, activeParameter: null, positionalIndex: 1 })?.name).toBe('B');
  });

  it('is null with nothing current or no command', () => {
    expect(currentParameter(at({}))).toBeNull();
    expect(currentParameter({ command: null, activeParameter: 'Path', positionalIndex: null })).toBeNull();
  });
});

describe('parameterSignature', () => {
  it('shows a value placeholder except for a switch', () => {
    expect(parameterSignature(param('Path', { type: 'string[]' }))).toBe('-Path <string[]>');
    expect(parameterSignature(param('Recurse', { isSwitch: true, type: 'switch' }))).toBe('-Recurse');
  });
});

describe('syntaxSegments', () => {
  const syntax = gci.parameterSets[0].syntax;
  const active = (name: string | null, s = syntax) =>
    syntaxSegments(s, name).filter((x) => x.active).map((x) => x.text);

  it('highlights a positional parameter with its whole optional group', () => {
    expect(active('Path')).toEqual(['[[-Path] <string[]>]']);
    expect(active('Filter')).toEqual(['[[-Filter] <string>]']);
  });

  it('highlights a switch group', () => {
    expect(active('Recurse')).toEqual(['[-Recurse]']);
  });

  it('highlights a mandatory named parameter with its value', () => {
    expect(active('LiteralPath', gci.parameterSets[1].syntax)).toEqual(['-LiteralPath <string[]>']);
  });

  it('does not match a parameter that merely starts with the name', () => {
    expect(active('Literal', gci.parameterSets[1].syntax)).toEqual([]);
  });

  it('keeps the whole text in order', () => {
    expect(syntaxSegments(syntax, 'Filter').map((s) => s.text).join('')).toBe(syntax);
    expect(syntaxSegments(syntax, null)).toEqual([{ text: syntax, active: false }]);
  });
});

describe('sameHelp', () => {
  it('compares what the popup draws', () => {
    expect(sameHelp(at({ activeParameter: 'Path' }), at({ activeParameter: 'Path' }))).toBe(true);
    expect(sameHelp(at({ activeParameter: 'Path' }), at({ activeParameter: 'Filter' }))).toBe(false);
    expect(sameHelp(null, at({}))).toBe(false);
    expect(sameHelp(null, null)).toBe(true);
  });
});
