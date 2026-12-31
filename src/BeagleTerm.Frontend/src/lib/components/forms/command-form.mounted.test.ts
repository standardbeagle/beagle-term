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

async function settle() {
  for (let i = 0; i < 6; i++) { await tick(); await Promise.resolve(); }
}

/**
 * Waits for what the test reads next, never for a fixed time. The form renders after the daemon's read answers and
 * the line is built a debounce (120 ms) after that: a fixed 200 ms wait raced both, and lost whenever the read or the
 * first render took over ~80 ms (a slow read, or a test worker starved of CPU on a loaded runner).
 */
async function until(check: () => unknown) {
  await vi.waitFor(() => { if (check() === false) throw new Error('not yet'); }, { timeout: 5_000, interval: 10 });
  await settle();
}
const lastBuild = (builds: Array<Record<string, unknown>>) => builds.at(-1) as { set?: string; values?: Record<string, unknown> } | undefined;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
  tryRequest.mockReset();
});

function setup(values: Record<string, unknown> = {}, readDelayMs = 0) {
  const builds: Array<Record<string, unknown>> = [];
  tryRequest.mockImplementation(async (type: string, payload: Record<string, unknown>) => {
    if (type === 'sm:form-read') {
      if (readDelayMs) await new Promise(r => setTimeout(r, readDelayMs));
      return { ok: true, value: { form, values, fromSelection: false } };
    }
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
  // The line is built a debounce (120 ms) after the form first renders, and the first render waits for the daemon's
  // read: a slow read (or a starved test worker) moves the first build past any fixed wait.
  it.each([0, 150])('shows a tab per set and a field per parameter, and Run waits for the mandatory ones (read answered after %i ms)', async (readDelayMs) => {
    const { onRun } = setup({}, readDelayMs);
    await until(() => expect(host!.querySelector('[data-testid="form-missing"]')?.textContent).toContain('-Name'));

    expect(host!.querySelectorAll('[role="tab"]')).toHaveLength(2);
    expect([...host!.querySelectorAll('[data-testid="form-field"]')].map(f => f.getAttribute('data-parameter'))).toEqual(['Name', 'Force']);
    expect(host!.querySelector('[data-testid="form-missing"]')?.textContent).toContain('-Name');
    const run = host!.querySelector('[data-testid="form-run"]') as HTMLButtonElement;
    expect(run.disabled).toBe(true);

    const name = host!.querySelector('#cf-Name') as HTMLInputElement;
    name.value = 'spooler, w32time';
    name.dispatchEvent(new Event('input', { bubbles: true }));
    (host!.querySelector('#cf-Force') as HTMLInputElement).click();
    await until(() => expect(host!.querySelector('[data-testid="form-line"]')?.textContent).toBe("Stop-Service -Name 'spooler', 'w32time' -Force"));

    expect(run.disabled).toBe(false);
    run.click();
    expect(onRun).toHaveBeenCalledWith("Stop-Service -Name 'spooler', 'w32time' -Force");
  });

  it('takes the keyboard at once, and gives it to the first field when the command is read', async () => {
    setup({}, 50);
    await until(() => expect(document.activeElement).toBe(host!.querySelector('[data-testid="command-form"]')));
    await until(() => expect(document.activeElement).toBe(host!.querySelector('#cf-Name')));
  });

  it('binds a pipeline parameter to $sel and clicking an example inserts it', async () => {
    const { onInsert, builds } = setup();
    await until(() => expect(host!.querySelectorAll('[role="tab"]')).toHaveLength(2));
    (host!.querySelectorAll('[role="tab"]')[1] as HTMLButtonElement).click();
    await until(() => expect(host!.querySelector('.cf-sel input')).not.toBeNull());
    (host!.querySelector('.cf-sel input') as HTMLInputElement).click();
    await until(() => expect(host!.querySelector('[data-testid="form-line"]')?.textContent).toBe('$sel | Stop-Service'));
    expect(lastBuild(builds)).toMatchObject({ set: 'InputObject', values: { InputObject: { $sel: true } } });

    (host!.querySelector('[data-testid="form-example"]') as HTMLButtonElement).click();
    expect(onInsert).toHaveBeenCalledWith('Stop-Service -Name spooler');
  });

  it.each(['click', 'Ctrl+Enter'])('%s right after an edit runs the edited values, not the line built before', async (how) => {
    const { onRun } = setup({ Name: ['bits'] });
    await until(() => expect(host!.querySelector('[data-testid="form-line"]')?.textContent).toBe("Stop-Service -Name 'bits'"));

    const name = host!.querySelector('#cf-Name') as HTMLInputElement;
    name.value = 'spooler';
    name.dispatchEvent(new Event('input', { bubbles: true }));
    await tick();
    if (how === 'click') (host!.querySelector('[data-testid="form-run"]') as HTMLButtonElement).click();
    else name.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', ctrlKey: true, bubbles: true }));

    await until(() => expect(onRun).toHaveBeenCalled());
    expect(onRun.mock.calls).toEqual([["Stop-Service -Name 'spooler'"]]);
  });

  it('Run takes a press right after the last mandatory value is filled in', async () => {
    const { onRun } = setup();
    const run = () => host!.querySelector('[data-testid="form-run"]') as HTMLButtonElement;
    await until(() => expect(host!.querySelector('[data-testid="form-missing"]')).not.toBeNull());
    expect(run().disabled).toBe(true);
    const name = host!.querySelector('#cf-Name') as HTMLInputElement;
    name.value = 'spooler';
    name.dispatchEvent(new Event('input', { bubbles: true }));
    await tick();
    run().click();
    await until(() => expect(onRun).toHaveBeenCalled());
    expect(onRun.mock.calls).toEqual([["Stop-Service -Name 'spooler'"]]);
  });

  it('runs nothing when the edited line could not be built, and a further edit takes the press back', async () => {
    const { onRun } = setup({ Name: ['bits'] });
    await until(() => expect(host!.querySelector('[data-testid="form-line"]')?.textContent).toBe("Stop-Service -Name 'bits'"));
    const run = host!.querySelector('[data-testid="form-run"]') as HTMLButtonElement;
    const name = host!.querySelector('#cf-Name') as HTMLInputElement;
    const type = async (text: string) => {
      name.value = text;
      name.dispatchEvent(new Event('input', { bubbles: true }));
      await tick();
    };
    const answers: Array<(v: unknown) => void> = [];
    tryRequest.mockImplementation(() => new Promise((resolve) => answers.push(resolve)));

    await type('spooler');
    run.click();
    expect(answers).toHaveLength(1);
    answers[0]({ ok: false, error: { code: 'disconnected', message: 'The link dropped.' } });
    await until(() => expect(host!.textContent).toContain('The link dropped.'));
    expect(onRun).not.toHaveBeenCalled();

    run.click();
    expect(answers).toHaveLength(2);
    await type('spooler2');
    answers[1]({ ok: true, value: { commandLine: 'older', missing: [], problems: [], usesSelection: false, ready: true } });
    await settle();
    expect(onRun).not.toHaveBeenCalled();
  });

  it('opens prefilled from a typed line', async () => {
    setup({ Name: ['bits'] });
    await until(() => expect((host!.querySelector('#cf-Name') as HTMLInputElement | null)?.value).toBe('bits'));
  });
});

describe('command form for a command that takes free text', () => {
  function setupFree(schema: CommandFormSchema, values: Record<string, unknown> = {}) {
    const builds: Array<Record<string, unknown>> = [];
    tryRequest.mockImplementation(async (type: string, payload: Record<string, unknown>) => {
      if (type === 'sm:form-read') return { ok: true, value: { form: schema, values, fromSelection: false } };
      builds.push(payload);
      const args = (payload.values as Record<string, unknown>)['$args'];
      return { ok: true, value: { commandLine: `${schema.name}${args ? ` ${args}` : ''}`, missing: [], problems: [], usesSelection: false, ready: true } };
    });
    const onRun = vi.fn();
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(CommandForm as never, { target: host, props: { line: `${schema.name} work`, sessionManagerId: 'sm-1', onRun, onInsert: vi.fn(), onClose: vi.fn() } }) as Record<string, unknown>;
    return { onRun, builds };
  }

  const cdsp = {
    name: 'cdsp', commandType: 'Function', module: null, source: 'profile', sourcePath: '/home/u/.psbashrc', arguments: 'free',
    synopsis: null, description: null, hasCommonParameters: false, hasDynamicParameters: false, noParameters: false, examples: [],
    parameterSets: [{ name: '__AllParameterSets', isDefault: true, parameters: [] }],
  } as CommandFormSchema;

  it('a profile function that reads $args gets an Arguments field, prefilled from the line, and runs with it', async () => {
    const { onRun, builds } = setupFree(cdsp, { $args: 'work' });
    await until(() => expect(lastBuild(builds)?.values).toEqual({ $args: 'work' }));

    const input = host!.querySelector('[data-testid="form-arguments"] input') as HTMLInputElement;
    expect(input.value).toBe('work');
    expect(host!.querySelector('[data-testid="form-source"]')?.textContent).toBe('profile');
    expect(host!.querySelector('[data-testid="form-no-parameters"]')).toBeNull();
    expect(builds.at(-1)?.values).toEqual({ $args: 'work' });

    input.value = 'work --deep';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    await until(() => expect(host!.querySelector('[data-testid="form-line"]')?.textContent).toContain('cdsp work --deep'));
    expect(lastBuild(builds)?.values).toEqual({ $args: 'work --deep' });

    const run = host!.querySelector('[data-testid="form-run"]') as HTMLButtonElement;
    expect(run.disabled).toBe(false);
    run.click();
    expect(onRun).toHaveBeenCalledWith('cdsp work --deep');
  });

  it('a native program gets the same field, says what it is, and can be run', async () => {
    const git = { ...cdsp, name: 'git', commandType: 'Application', source: null, sourcePath: null, arguments: 'native',
      path: '/usr/bin/git', noParameters: true, parameterSets: [] } as CommandFormSchema;
    const { onRun, builds } = setupFree(git, { $args: 'work' });
    await until(() => expect(builds.length).toBeGreaterThan(0));

    expect(host!.querySelector('[data-testid="form-arguments-note"]')?.textContent).toContain('/usr/bin/git');
    expect(host!.textContent).not.toContain('is not a PowerShell command');
    (host!.querySelector('[data-testid="form-run"]') as HTMLButtonElement).click();
    expect(onRun).toHaveBeenCalledWith('git work');
  });

  it('a function that takes nothing says so, and the form still runs it', async () => {
    const plain = { ...cdsp, arguments: 'none' } as CommandFormSchema;
    const { onRun, builds } = setupFree(plain);
    await until(() => expect(builds.length).toBeGreaterThan(0));

    expect(host!.querySelector('[data-testid="form-arguments"]')).toBeNull();
    expect(host!.querySelector('[data-testid="form-no-parameters"]')?.textContent).toContain('cdsp takes no parameters');
    (host!.querySelector('[data-testid="form-run"]') as HTMLButtonElement).click();
    expect(onRun).toHaveBeenCalledWith('cdsp');
  });
});
