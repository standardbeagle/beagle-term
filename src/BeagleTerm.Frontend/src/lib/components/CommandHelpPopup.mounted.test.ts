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
  extra: { placement?: 'above' | 'below'; maxHeight?: number; mode?: 'command' | 'parameter' } = {},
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
});
