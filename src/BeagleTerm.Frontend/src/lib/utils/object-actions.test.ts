import { describe, it, expect } from 'vitest';
import type { ObjectActionDef, ObjectData } from '$lib/types';
import {
  buildActionCommand, findSessionProcess, processIdOf, quotePowerShellLiteral, resolveActionValue
} from './object-actions';

function row(properties: Record<string, unknown>): ObjectData {
  return { id: 'r1', typeName: 'T', displayName: 'row', kind: 'fileInfo', properties } as unknown as ObjectData;
}

function action(value: string, args?: string[], actionType = 'execute'): ObjectActionDef {
  return { icon: '', label: 'Open', title: '', actionType, value, arguments: args };
}

describe('quotePowerShellLiteral', () => {
  it('leaves expression syntax inert inside single quotes', () => {
    expect(quotePowerShellLiteral('$(Remove-Item ~ -Recurse).txt')).toBe("'$(Remove-Item ~ -Recurse).txt'");
    expect(quotePowerShellLiteral('a`"; calc; "$env:X')).toBe("'a`\"; calc; \"$env:X'");
  });

  it('doubles every character PowerShell accepts as a closing single quote', () => {
    expect(quotePowerShellLiteral("it's")).toBe("'it''s'");
    expect(quotePowerShellLiteral('a\u2019; calc; \u2018')).toBe("'a\u2019\u2019; calc; \u2018\u2018'");
    expect(quotePowerShellLiteral('\u201A\u201B')).toBe("'\u201A\u201A\u201B\u201B'");
  });
});

describe('buildActionCommand', () => {
  it('appends each named property as one literal argument', () => {
    const built = buildActionCommand(
      action('Invoke-Item -LiteralPath', ['FullName']),
      row({ FullName: 'C:\\tmp\\$(calc).txt' })
    );
    expect(built).toEqual({ ok: true, command: "Invoke-Item -LiteralPath 'C:\\tmp\\$(calc).txt'" });
  });

  it('quotes a numeric id rather than trusting it to be one', () => {
    expect(buildActionCommand(action('Stop-Process -Id', ['Id']), row({ Id: 4242 })))
      .toEqual({ ok: true, command: "Stop-Process -Id '4242'" });
    expect(buildActionCommand(action('Stop-Process -Id', ['Id']), row({ Id: '1; calc' })))
      .toEqual({ ok: true, command: "Stop-Process -Id '1; calc'" });
  });

  it('refuses a template that would splice row text into the command', () => {
    const built = buildActionCommand(action('Invoke-Item "{FullName}"'), row({ FullName: '$(calc)' }));
    expect(built.ok).toBe(false);
  });

  it('refuses when the row lacks an argument, instead of running the command without it', () => {
    expect(buildActionCommand(action('Stop-Process -Id', ['Id']), row({})).ok).toBe(false);
    expect(buildActionCommand(action('Stop-Process -Id', ['Id']), row({ Id: '' })).ok).toBe(false);
    expect(buildActionCommand(action('Stop-Process -Id', ['Id']), row({ Id: { nested: 1 } })).ok).toBe(false);
  });

  it('runs a command that takes no row data as written', () => {
    expect(buildActionCommand(action('Get-Date'), row({}))).toEqual({ ok: true, command: 'Get-Date' });
  });
});

describe('resolveActionValue', () => {
  it('substitutes properties for a value that is used, not run', () => {
    expect(resolveActionValue('{FullName}', row({ FullName: '/work/$(x)' }))).toBe('/work/$(x)');
    expect(resolveActionValue('{Missing}', row({}))).toBe('row');
  });
});

describe('findSessionProcess', () => {
  const desktops = [
    { id: 'd1', processes: [{ id: 'p1', sessionManagerId: 'sm-local' }] },
    { id: 'd2', processes: [{ id: 'p2', sessionManagerId: 'sm-ssh' }, { id: 'p3', sessionManagerId: 'sm-local' }] }
  ];

  it('finds the process holding the session, wherever the user is now', () => {
    expect(findSessionProcess(desktops, 'd1', 'sm-ssh')).toEqual({ desktopId: 'd2', processId: 'p2' });
  });

  it('prefers the given desktop when the session is open on several', () => {
    expect(findSessionProcess(desktops, 'd2', 'sm-local')).toEqual({ desktopId: 'd2', processId: 'p3' });
    expect(findSessionProcess(desktops, 'd1', 'sm-local')).toEqual({ desktopId: 'd1', processId: 'p1' });
  });

  it('answers null for a session nothing holds, never another session', () => {
    expect(findSessionProcess(desktops, 'd1', 'sm-gone')).toBeNull();
  });
});

describe('processIdOf', () => {
  it('reads the id under any of the names process rows use', () => {
    expect(processIdOf(row({ Id: 12 }))).toBe(12);
    expect(processIdOf(row({ ProcessId: '34' }))).toBe(34);
    expect(processIdOf(row({ PID: 56 }))).toBe(56);
    expect(processIdOf(row({ Name: 'x' }))).toBeNull();
  });
});
