// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(
    resolve(dirname(packagePath), pkg.module)
  );
});

import { mount, unmount, flushSync } from 'svelte';
import AcpSettingControls from './AcpSettingControls.svelte';
import { groupedChoices, type AcpConfigOption } from '$lib/stores/acp-chat-state.svelte';

let mounted: ReturnType<typeof mount> | null = null;
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
});

function render(options: AcpConfigOption[], onchange = vi.fn(), disabled = false) {
  const target = document.createElement('div');
  document.body.appendChild(target);
  mounted = mount(AcpSettingControls, { target, props: { options, agentLabel: 'codex-acp', disabled, onchange } });
  flushSync();
  return { target, onchange };
}

describe('AcpSettingControls', () => {
  it('renders a boolean setting as a toggle and sends its new state as text', () => {
    const { target, onchange } = render([
      { id: 'fast-mode', name: 'Fast mode', type: 'boolean', currentValue: 'false' }
    ]);
    const box = target.querySelector<HTMLInputElement>('[data-testid="acp-setting-fast-mode"] input')!;
    expect(box.checked).toBe(false);
    box.checked = true;
    box.dispatchEvent(new Event('change', { bubbles: true }));
    expect(onchange).toHaveBeenCalledWith('fast-mode', 'true');
  });

  it("renders the agent's groups as optgroups, in the agent's order", () => {
    const { target } = render([{
      id: 'mode', name: 'Mode', type: 'select', currentValue: 'b',
      options: [
        { value: 'a', name: 'A', group: 'Safe' },
        { value: 'b', name: 'B', group: 'Safe' },
        { value: 'c', name: 'C', group: 'Full access' }
      ]
    }]);
    const groups = [...target.querySelectorAll('optgroup')].map((g) => g.label);
    expect(groups).toEqual(['Safe', 'Full access']);
    expect(target.querySelector<HTMLSelectElement>('select')!.value).toBe('b');
  });

  it('shows nothing for an agent that reports no settings, and a select with no values is not a dead control', () => {
    const { target } = render([{ id: 'empty', type: 'select', options: [] }]);
    expect(target.querySelector('select, input')).toBeNull();
  });

  it('disables every control while the chat is not connected', () => {
    const { target } = render([
      { id: 'fast', type: 'boolean', currentValue: 'true' },
      { id: 'mode', type: 'select', currentValue: 'a', options: [{ value: 'a' }, { value: 'b' }] }
    ], vi.fn(), true);
    for (const el of target.querySelectorAll<HTMLInputElement | HTMLSelectElement>('select, input')) {
      expect(el.disabled).toBe(true);
    }
  });
});

describe('groupedChoices', () => {
  it('keeps runs in order and leaves ungrouped values unnamed', () => {
    expect(groupedChoices([
      { value: '1' }, { value: '2', group: 'g' }, { value: '3', group: 'g' }, { value: '4' }
    ])).toEqual([
      { name: undefined, choices: [{ value: '1' }] },
      { name: 'g', choices: [{ value: '2', group: 'g' }, { value: '3', group: 'g' }] },
      { name: undefined, choices: [{ value: '4' }] }
    ]);
  });
});
