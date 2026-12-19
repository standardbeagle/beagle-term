import { describe, it, expect } from 'vitest';
import type { CommandHelpAtCursor, CommandHelpInfo, ParameterHelp } from '$lib/types/command-help';
import {
  argumentNote,
  commandSource,
  formButtonTitle,
  syntaxWorthShowing,
  currentParameter,
  dismissalAfterEdit,
  helpMode,
  helpShows,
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

describe('helpMode / helpShows', () => {
  const quiet = { listOpen: false, answered: true, offered: [] as string[] };

  it('says which command while its name is typed, and yields only to an open list', () => {
    const naming = at({ onCommandName: true });
    expect(helpMode(naming)).toBe('command');
    expect(helpShows(naming, quiet)).toBe(true);
    expect(helpShows(naming, { ...quiet, answered: false, offered: ['command'] })).toBe(true);
    expect(helpShows(naming, { ...quiet, listOpen: true })).toBe(false);
  });

  it('switches to the parameter once the command is entered', () => {
    expect(helpMode(at({ onCommandName: false, positionalIndex: 0 }))).toBe('parameter');
    // Entered, but nothing under the caret to describe: no popup at all.
    expect(helpMode(at({ onCommandName: false }))).toBeNull();
  });

  it('gets out of the way of a directory lookup, and does not flash up before one', () => {
    const path = at({ onCommandName: false, positionalIndex: 0 });
    expect(helpShows(path, { ...quiet, offered: ['providerContainer'] })).toBe(false);
    expect(helpShows(path, { ...quiet, answered: false })).toBe(false);
    expect(helpShows(path, quiet)).toBe(true);
  });

  it('stays up while the parameter name itself is completed', () => {
    const typing = at({ onCommandName: false, activeParameter: 'Recurse' });
    expect(helpShows(typing, { ...quiet, offered: ['parameterName'] })).toBe(true);
  });

  it('keeps the old popup for a daemon that does not say where the caret is', () => {
    expect(helpMode(at({ positionalIndex: 0 }))).toBe('command');
  });
});

describe('dismissalAfterEdit', () => {
  it('keeps an Escape for the line being typed, and ends it with the line', () => {
    expect(dismissalAfterEdit('Get-ChildItem', 'Get-ChildItem -Pa')).toBe('Get-ChildItem');
    expect(dismissalAfterEdit('Get-ChildItem', '')).toBeNull();
    expect(dismissalAfterEdit('Get-ChildItem', '   ')).toBeNull();
    expect(dismissalAfterEdit(null, 'Get-ChildItem')).toBeNull();
  });
});

describe('where a command comes from and how it takes arguments', () => {
  const info = (extra: Partial<CommandHelpInfo> = {}): CommandHelpInfo => ({
    name: 'cdsp', commandType: 'Function', module: null, aliasOf: null, synopsis: null, description: null, path: null,
    hasCommonParameters: false, parameterSets: [{ name: '__AllParameterSets', isDefault: true, syntax: 'cdsp', parameters: [] }],
    ...extra,
  });

  it('names the daemon\'s source, a real module, and never the internal dynamic module', () => {
    expect(commandSource(info({ source: 'profile', sourcePath: '/h/.psbashrc' }))).toEqual({ label: 'profile', path: '/h/.psbashrc' });
    expect(commandSource(info({ module: 'posh-git' }))).toEqual({ label: 'posh-git', path: null });
    expect(commandSource(info({ module: '__DynamicModule_2441b7e8-8846-4c5f-922a-754ade1304a7' }))).toBeNull();
    expect(commandSource(info())).toBeNull();
  });

  it('describes free, none and native commands, and leaves a declared signature alone', () => {
    expect(argumentNote(info({ arguments: 'free' }))).toContain('$args');
    expect(argumentNote(info({ arguments: 'none' }))).toBe('Takes no parameters.');
    expect(argumentNote(info({ name: 'git', commandType: 'Application', parameterSets: [], arguments: 'native' }))).toContain('git --help');
    // An older daemon: no `arguments`, and nothing declared.
    expect(argumentNote(info())).toBe('Takes no parameters.');
    expect(argumentNote(info({ parameterSets: [{ name: 'A', isDefault: true, syntax: 'cdsp [-a] <string>', parameters: [param('a')] }] }))).toBeNull();
  });

  it('drops a syntax line that only repeats the name', () => {
    const help = info();
    expect(syntaxWorthShowing(help, help.parameterSets[0])).toBe(false);
    expect(syntaxWorthShowing(help, { name: 'A', isDefault: true, syntax: 'cdsp [-a] <string>', parameters: [] })).toBe(true);
  });

  it('titles the form button by what the form can do', () => {
    expect(formButtonTitle(info({ arguments: 'free' }), 'Ctrl+Shift+F')).toContain('arguments');
    expect(formButtonTitle(info({ arguments: 'none' }), 'Ctrl+Shift+F')).toContain('takes no parameters');
    expect(formButtonTitle(info({ parameterSets: [{ name: 'A', isDefault: true, syntax: 'cdsp -a', parameters: [param('a')] }] }), 'K')).toContain('parameters as a form (K)');
  });
});
