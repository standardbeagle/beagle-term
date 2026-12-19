// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL popup; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, flushSync } from 'svelte';
import CommandHelpPopup from './CommandHelpPopup.svelte';
import type { CommandHelpAtCursor } from '$lib/types/command-help';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

function render(
  help: CommandHelpAtCursor,
  onDismiss?: () => void,
  extra: { placement?: 'above' | 'below'; maxHeight?: number; mode?: 'command' | 'parameter'; onForm?: () => void } = {},
) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(CommandHelpPopup, { target: host, props: { help, onDismiss, ...extra } });
  flushSync();
  return host.querySelector('[data-testid="command-help"]') as HTMLElement;
}

const widget = (extra: Partial<CommandHelpAtCursor> = {}): CommandHelpAtCursor => ({
  activeParameter: null,
  positionalIndex: null,
  command: {
    name: 'Invoke-Widget', commandType: 'Function', module: null, aliasOf: 'iw',
    synopsis: 'Spins a widget.', description: null, path: null, hasCommonParameters: true,
    parameterSets: [
      {
        name: 'ByName', isDefault: true,
        syntax: 'Invoke-Widget [-Name] <string> [-Speed <string>] [-Reverse] [<CommonParameters>]',
        parameters: [
          { name: 'Name', type: 'string', mandatory: true, position: 0, valueFromPipeline: false,
            isSwitch: false, aliases: [], validValues: null, description: 'The widget to spin.' },
          { name: 'Speed', type: 'string', mandatory: false, position: null, valueFromPipeline: false,
            isSwitch: false, aliases: ['s'], validValues: ['Slow', 'Fast'], description: null },
        ],
      },
      { name: 'A', isDefault: false, syntax: 'Invoke-Widget -A', parameters: [] },
      { name: 'B', isDefault: false, syntax: 'Invoke-Widget -B', parameters: [] },
      { name: 'C', isDefault: false, syntax: 'Invoke-Widget -C', parameters: [] },
    ],
  },
  ...extra,
});

describe('CommandHelpPopup', () => {
  it('shows the command, its alias, synopsis and syntax', () => {
    const el = render(widget());

    expect(el.dataset.command).toBe('Invoke-Widget');
    expect(el.textContent).toContain('iw →');
    expect(el.textContent).toContain('Spins a widget.');
    expect(el.querySelectorAll('.syntax-line')).toHaveLength(3);
    expect(el.textContent).toContain('+1 more parameter set');
    expect(el.querySelector('[data-testid="command-help-parameter"]')).toBeNull();
  });

  it('describes and highlights the parameter being typed', () => {
    const el = render(widget({ activeParameter: 'Speed' }));

    expect(el.dataset.parameter).toBe('Speed');
    expect(el.querySelector('mark')?.textContent).toBe('[-Speed <string>]');
    const detail = el.querySelector('[data-testid="command-help-parameter"]')!;
    expect(detail.textContent).toContain('-Speed <string>');
    expect(detail.textContent).toContain('-s');
    expect([...detail.querySelectorAll('.valid-values code')].map((c) => c.textContent)).toEqual(['Slow', 'Fast']);
  });

  it('maps a bare word to its positional parameter', () => {
    const el = render(widget({ positionalIndex: 0 }));

    const detail = el.querySelector('[data-testid="command-help-parameter"]')!;
    expect(detail.textContent).toContain('required');
    expect(detail.textContent).toContain('position 0');
    expect(detail.textContent).toContain('The widget to spin.');
  });

  it('once the command is entered, shows just the parameter under its name', () => {
    const el = render(widget({ positionalIndex: 0, onCommandName: false }), undefined, { mode: 'parameter' });

    expect(el.dataset.mode).toBe('parameter');
    expect(el.textContent).toContain('Invoke-Widget');
    expect(el.textContent).not.toContain('Spins a widget.');
    expect(el.querySelectorAll('.syntax-line')).toHaveLength(0);
    expect(el.querySelector('[data-testid="command-help-parameter"]')?.textContent).toContain('The widget to spin.');
  });

  it('opens above by default and below when the bar is at the top', () => {
    const above = render(widget());
    expect(above.dataset.placement).toBe('above');
    expect(above.classList.contains('placement-below')).toBe(false);
    unmount(mounted!); mounted = null; host!.remove();

    const below = render(widget(), undefined, { placement: 'below', maxHeight: 180 });
    expect(below.dataset.placement).toBe('below');
    expect(below.classList.contains('placement-below')).toBe(true);
    expect(below.style.maxHeight).toBe('180px');
  });

  it('dismisses through its button', () => {
    const onDismiss = vi.fn();
    const el = render(widget(), onDismiss);

    (el.querySelector('.dismiss') as HTMLButtonElement).click();

    expect(onDismiss).toHaveBeenCalledOnce();
  });

  it('lists the parameters the command takes: name, type, required or optional, position', () => {
    const el = render(widget());

    const rows = [...el.querySelectorAll('[data-testid="command-help-parameters"] .param-row')] as HTMLElement[];
    expect(rows.map((r) => r.dataset.parameter)).toEqual(['Name', 'Speed']);
    expect(rows[0].textContent).toContain('-Name');
    expect(rows[0].textContent).toContain('string');
    expect(rows[0].textContent).toContain('required');
    expect(rows[0].textContent).toContain('position 0');
    expect(rows[1].textContent).toContain('optional');
  });

  // The screenshot: a ps-bash profile function on a Linux host, shown as "Function · __DynamicModule_<guid>" over a
  // bare `cdsp`.
  const cdsp = (extra: Partial<NonNullable<CommandHelpAtCursor['command']>> = {}): CommandHelpAtCursor => ({
    activeParameter: null,
    positionalIndex: null,
    onCommandName: true,
    command: {
      name: 'cdsp', commandType: 'Function', module: '__DynamicModule_2441b7e8-8846-4c5f-922a-754ade1304a7',
      aliasOf: null, synopsis: null, description: null, path: null, hasCommonParameters: false,
      parameterSets: [{ name: '__AllParameterSets', isDefault: true, syntax: 'cdsp', parameters: [] }],
      ...extra,
    },
  });

  it('never names PowerShell\'s internal dynamic module, and names the real source', () => {
    const old = render(cdsp());
    expect(old.textContent).not.toContain('__DynamicModule');
    expect(old.querySelector('[data-testid="command-help-kind"]')?.textContent).toBe('Function');
    unmount(mounted!); mounted = null; host!.remove();

    const el = render(cdsp({ module: null, source: 'profile', sourcePath: '/home/u/.psbashrc' }));
    const kind = el.querySelector('[data-testid="command-help-kind"]') as HTMLElement;
    expect(kind.textContent).toBe('Function · profile');
    expect(kind.title).toBe('/home/u/.psbashrc');
  });

  it('says a function takes free arguments instead of showing its bare name as a signature', () => {
    const el = render(cdsp({ arguments: 'free' }));

    expect(el.querySelectorAll('.syntax-line')).toHaveLength(0);
    expect(el.querySelector('[data-testid="command-help-arguments"]')?.textContent).toContain('free arguments');
    expect(el.querySelector('[data-testid="command-help-parameters"]')).toBeNull();
  });

  it('says what a native program offers', () => {
    const el = render(cdsp({ name: 'git', commandType: 'Application', module: null, parameterSets: [], path: '/usr/bin/git', arguments: 'native' }));

    expect(el.textContent).toContain('/usr/bin/git');
    expect(el.querySelector('[data-testid="command-help-arguments"]')?.textContent).toContain('Native program');
  });

  it('offers the form for every command, labelled with its shortcut', () => {
    const onForm = vi.fn();
    for (const help of [widget(), cdsp({ arguments: 'free' }), cdsp({ arguments: 'none' }),
      cdsp({ name: 'git', commandType: 'Application', parameterSets: [], arguments: 'native' })]) {
      const el = render(help, undefined, { onForm });
      const button = el.querySelector('[data-testid="help-form"]') as HTMLButtonElement;
      expect(button).not.toBeNull();
      expect(button.textContent).toContain('Open form');
      expect(button.textContent).toContain('Ctrl+Shift+F');
      expect(button.title.length).toBeGreaterThan(0);
      button.click();
      unmount(mounted!); mounted = null; host!.remove();
    }
    expect(onForm).toHaveBeenCalledTimes(4);
  });

  it('explains on the button when the form has nothing to fill in', () => {
    const el = render(cdsp({ arguments: 'none' }), undefined, { onForm: () => {} });
    expect((el.querySelector('[data-testid="help-form"]') as HTMLButtonElement).title).toContain('takes no parameters');
    expect(el.querySelector('[data-testid="command-help-arguments"]')?.textContent).toBe('Takes no parameters.');
  });
});
