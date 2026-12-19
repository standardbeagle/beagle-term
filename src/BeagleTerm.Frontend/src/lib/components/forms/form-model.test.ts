import { describe, it, expect, vi, beforeEach } from 'vitest';

const { tryRequest } = vi.hoisted(() => ({ tryRequest: vi.fn() }));
vi.mock('$lib/stores/rpc', () => ({ tryRequest }));

import type { CommandFormParameter, CommandFormSchema } from '$lib/types/command-form';
import { ARGUMENTS_KEY, buildLine, initialSet, takesFreeText, isFilled, orderedParameters, placeholderFor, positionalValues, readForm, splitList, valuesFor } from './form-model';

const p = (name: string, over: Partial<CommandFormParameter> = {}): CommandFormParameter => ({
  name, kind: 'string', type: 'string', isArray: false, mandatory: false, position: null, valueFromPipeline: false,
  valueFromPipelineByPropertyName: false, isDynamic: false, aliases: [], validValues: null, multiple: false, min: null,
  max: null, minLength: null, maxLength: null, pattern: null, allowEmpty: false, default: null, description: null, ...over,
});

const form: CommandFormSchema = {
  name: 'Get-X', commandType: 'Cmdlet', module: null, synopsis: null, description: null, examples: [],
  hasCommonParameters: false, hasDynamicParameters: false, noParameters: false,
  parameterSets: [
    { name: 'ByName', isDefault: true, parameters: [p('Name', { position: 0 }), p('Force', { kind: 'switch' })] },
    { name: 'ById', isDefault: false, parameters: [p('Id', { kind: 'integer', mandatory: true }), p('Force', { kind: 'switch' })] },
  ],
};

beforeEach(() => tryRequest.mockReset());

describe('form model', () => {
  it('opens on the tab that takes the given values, else the default', () => {
    expect(initialSet(form, {})?.name).toBe('ByName');
    expect(initialSet(form, { Id: 3 })?.name).toBe('ById');
    expect(initialSet(form, { force: true })?.name).toBe('ByName');
  });

  it('keeps only the values a tab can bind', () => {
    expect(valuesFor(form.parameterSets[1], { Name: 'a', Id: 2, Force: true })).toEqual({ Id: 2, Force: true });
  });

  it('keeps free-text arguments only for a command that takes them', () => {
    expect(valuesFor(undefined, { [ARGUMENTS_KEY]: 'status -s' }, true)).toEqual({ $args: 'status -s' });
    expect(valuesFor(undefined, { [ARGUMENTS_KEY]: '  ' }, true)).toEqual({});
    expect(valuesFor(form.parameterSets[1], { Id: 2, [ARGUMENTS_KEY]: 'x' })).toEqual({ Id: 2 });
    expect(takesFreeText({ arguments: 'free' })).toBe(true);
    expect(takesFreeText({ arguments: 'native' })).toBe(true);
    expect(takesFreeText({ arguments: 'none' })).toBe(false);
    expect(takesFreeText({})).toBe(false);
  });

  it('knows what is filled', () => {
    expect(isFilled('')).toBe(false);
    expect(isFilled(false)).toBe(false);
    expect(isFilled([])).toBe(false);
    expect(isFilled({ $expr: ' ' })).toBe(false);
    expect(isFilled({ $sel: true })).toBe(true);
    expect(isFilled(0)).toBe(true);
  });

  it('orders mandatory first, then by position', () => {
    const set = { name: 's', isDefault: true, parameters: [p('C'), p('B', { position: 1 }), p('A', { mandatory: true }), p('Z', { position: 0 })] };
    expect(orderedParameters(set).map(x => x.name)).toEqual(['A', 'Z', 'B', 'C']);
  });

  it('collects positional values by position for a dynamic re-read', () => {
    const set = { name: 's', isDefault: true, parameters: [p('Filter', { position: 1 }), p('Path', { position: 0 }), p('Other')] };
    expect(positionalValues(set, { Filter: '*.cs', Path: 'Cert:\\', Other: 'x' })).toEqual(['Cert:\\', '*.cs']);
  });

  it('hints with the default, else the type', () => {
    expect(placeholderFor(p('Count', { default: '10', type: 'int' }))).toBe('default: 10');
    expect(placeholderFor(p('Name', { isArray: true, type: 'string[]' }))).toContain('commas');
    expect(splitList(' a, b ,,c ')).toEqual(['a', 'b', 'c']);
  });

  it('reads and builds through the session', async () => {
    tryRequest.mockResolvedValueOnce({ ok: true, value: { form, values: { Name: 'a' }, fromSelection: true } });
    const read = await readForm('sm-1', { line: 'Get-X a' });
    expect(tryRequest).toHaveBeenLastCalledWith('sm:form-read', { sessionManagerId: 'sm-1', line: 'Get-X a' }, expect.anything());
    expect(read).toEqual({ ok: true, form, values: { Name: 'a' }, fromSelection: true });

    tryRequest.mockResolvedValueOnce({ ok: true, value: { commandLine: "Get-X -Name 'a'", missing: [], problems: [], usesSelection: false, ready: true } });
    const built = await buildLine('sm-1', 'Get-X', 'ByName', { Name: 'a' });
    expect(tryRequest).toHaveBeenLastCalledWith('sm:form-build', { sessionManagerId: 'sm-1', command: 'Get-X', set: 'ByName', values: { Name: 'a' } }, expect.anything());
    expect(built.ok && built.value.commandLine).toBe("Get-X -Name 'a'");

    tryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'The session is busy running a command' } });
    expect(await readForm('sm-1', { command: 'Get-X' })).toEqual({ ok: false, error: 'The session is busy running a command' });
  });
});
