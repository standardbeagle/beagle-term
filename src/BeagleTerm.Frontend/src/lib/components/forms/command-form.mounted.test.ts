// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { tryRequest } = vi.hoisted(() => ({ tryRequest: vi.fn() }));
vi.mock('$lib/stores/rpc', () => ({ tryRequest }));

import { mount, unmount, tick } from 'svelte';
import CommandForm from './CommandForm.svelte';
import type { CommandFormSchema } from '$lib/types/command-form';

const param = (name: string, over: Record<string, unknown> = {}) => ({
  name, kind: 'string', type: 'string', isArray: false, mandatory: false, position: null, valueFromPipeline: false,
  valueFromPipelineByPropertyName: false, isDynamic: false, aliases: [], validValues: null, multiple: false, min: null,
  max: null, minLength: null, maxLength: null, pattern: null, allowEmpty: false, default: null, description: null, ...over,
});

const form: CommandFormSchema = {
  name: 'Stop-Service', commandType: 'Cmdlet', module: 'Microsoft.PowerShell.Management', synopsis: 'Stops services.',
  description: null, hasCommonParameters: true, hasDynamicParameters: false, noParameters: false,
  examples: [{ title: 'Example 1', code: 'Stop-Service -Name spooler', remarks: null }],
  parameterSets: [
    { name: 'Default', isDefault: true, parameters: [
      param('Name', { mandatory: true, position: 0, type: 'string[]', isArray: true, valueFromPipelineByPropertyName: true }),
      param('Force', { kind: 'switch', type: 'switch' }),
    ] },
    { name: 'InputObject', isDefault: false, parameters: [param('InputObject', { kind: 'expression', type: 'ServiceController[]', valueFromPipeline: true, mandatory: true })] },
  ],
} as CommandFormSchema;

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

async function settle(ms = 0) {
  if (ms) await new Promise(r => setTimeout(r, ms));
  for (let i = 0; i < 6; i++) { await tick(); await Promise.resolve(); }
}

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
  tryRequest.mockReset();
});

function setup(values: Record<string, unknown> = {}) {
  const builds: Array<Record<string, unknown>> = [];
  tryRequest.mockImplementation(async (type: string, payload: Record<string, unknown>) => {
    if (type === 'sm:form-read') return { ok: true, value: { form, values, fromSelection: false } };
    builds.push(payload);
    const v = payload.values as Record<string, unknown>;
    const ready = !!v.Name || !!v.InputObject;
    const line = v.InputObject ? '$sel | Stop-Service' : `Stop-Service${v.Name ? ` -Name '${(v.Name as string[]).join("', '")}'` : ''}${v.Force ? ' -Force' : ''}`;
    return { ok: true, value: { commandLine: line, missing: ready ? [] : ['Name'], problems: [], usesSelection: !!v.InputObject, ready } };
  });
  const onRun = vi.fn();
  const onInsert = vi.fn();
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(CommandForm as never, { target: host, props: { command: 'Stop-Service', sessionManagerId: 'sm-1', onRun, onInsert, onClose: vi.fn() } }) as Record<string, unknown>;
  return { onRun, onInsert, builds };
}

describe('command form', () => {
  it('shows a tab per set and a field per parameter, and Run waits for the mandatory ones', async () => {
    const { onRun } = setup();
    await settle(200);

    expect(host!.querySelectorAll('[role="tab"]')).toHaveLength(2);
    expect([...host!.querySelectorAll('[data-testid="form-field"]')].map(f => f.getAttribute('data-parameter'))).toEqual(['Name', 'Force']);
    expect(host!.querySelector('[data-testid="form-missing"]')?.textContent).toContain('-Name');
    const run = host!.querySelector('[data-testid="form-run"]') as HTMLButtonElement;
    expect(run.disabled).toBe(true);

    const name = host!.querySelector('#cf-Name') as HTMLInputElement;
    name.value = 'spooler, w32time';
    name.dispatchEvent(new Event('input', { bubbles: true }));
    (host!.querySelector('#cf-Force') as HTMLInputElement).click();
    await settle(200);

    expect(host!.querySelector('[data-testid="form-line"]')?.textContent).toBe("Stop-Service -Name 'spooler', 'w32time' -Force");
    expect(run.disabled).toBe(false);
    run.click();
    expect(onRun).toHaveBeenCalledWith("Stop-Service -Name 'spooler', 'w32time' -Force");
  });

  it('binds a pipeline parameter to $sel and clicking an example inserts it', async () => {
    const { onInsert, builds } = setup();
    await settle(200);
    (host!.querySelectorAll('[role="tab"]')[1] as HTMLButtonElement).click();
    await settle();
    (host!.querySelector('.cf-sel input') as HTMLInputElement).click();
    await settle(200);
    expect(builds.at(-1)).toMatchObject({ set: 'InputObject', values: { InputObject: { $sel: true } } });
    expect(host!.querySelector('[data-testid="form-line"]')?.textContent).toBe('$sel | Stop-Service');

    (host!.querySelector('[data-testid="form-example"]') as HTMLButtonElement).click();
    expect(onInsert).toHaveBeenCalledWith('Stop-Service -Name spooler');
  });

  it('opens prefilled from a typed line', async () => {
    setup({ Name: ['bits'] });
    await settle(200);
    expect((host!.querySelector('#cf-Name') as HTMLInputElement).value).toBe('bits');
  });
});
