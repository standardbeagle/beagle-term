// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Force Svelte's client build (the server build's flushSync and reactivity notify nobody).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick, flushSync } from 'svelte';
import ProjectPicker from './ProjectPicker.svelte';
import type { PickerChoice, PickerHost, PickerProject } from '$lib/utils/project-picker';

const FAR = 'dev@build:22';
const hosts: PickerHost[] = [{ key: 'local', label: 'This PC', reachable: true }, { key: FAR, label: 'build', reachable: true }];
const p = (name: string, over: Partial<PickerProject> = {}): PickerProject => ({
  hostKey: 'local', project: `repo:/w/${name}`, name, path: `/w/${name}`, pinned: false, usedAt: 0, lastActive: 0, offered: true, ...over
});
const projects = [p('alpha', { usedAt: 3 }), p('beta', { usedAt: 2 }), p('gamma', { usedAt: 1 }), p('delta', { hostKey: FAR })];

let host: HTMLElement;
let app: Record<string, unknown> | null = null;
const onselect = vi.fn<(c: PickerChoice) => void>();

async function render(props: Record<string, unknown> = {}) {
  host = document.createElement('div');
  document.body.appendChild(host);
  app = mount(ProjectPicker, { target: host, props: { hosts, projects, selected: { hostKey: 'local', project: 'repo:/w/beta' }, onselect, ...props } } as never);
  await settle();
}
async function settle() {
  for (let i = 0; i < 3; i++) { flushSync(); await tick(); }
}
const el = <T extends HTMLElement>(id: string) => host.querySelector<T>(`[data-testid="project-picker-${id}"]`);
const options = () => [...host.querySelectorAll<HTMLElement>('[data-testid="project-picker-option"]')];
const active = () => host.querySelector('[data-active="true"] .name')?.textContent;

async function key(k: string): Promise<boolean> {
  const outer = vi.fn();
  host.addEventListener('keydown', outer);
  el('filter')!.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true }));
  host.removeEventListener('keydown', outer);
  await settle();
  return outer.mock.calls.length > 0;
}
async function type(text: string) {
  el<HTMLInputElement>('filter')!.value = text;
  el('filter')!.dispatchEvent(new Event('input', { bubbles: true }));
  await settle();
}

afterEach(() => {
  if (app) void unmount(app);
  app = null;
  host.remove();
  onselect.mockClear();
});

describe('ProjectPicker', () => {
  it('opens under its button on the chosen project; arrows and Enter choose; it closes', async () => {
    await render();
    expect(options()).toHaveLength(0);
    el('button')!.click();
    await settle();
    expect(document.activeElement).toBe(el('filter'));
    expect(active()).toBe('beta');
    await key('ArrowDown');
    await key('ArrowDown');
    expect(active()).toBe('gamma');
    await key('Enter');
    expect(onselect).toHaveBeenCalledWith({ hostKey: 'local', project: 'repo:/w/gamma' });
    expect(el('list')).toBeNull();
    expect(document.activeElement).toBe(el('button'));
  });

  it('Esc closes the list alone: the form around it does not hear it', async () => {
    await render();
    el('button')!.click();
    await settle();
    expect(await key('Escape')).toBe(false);
    expect(el('list')).toBeNull();
    expect(onselect).not.toHaveBeenCalled();
  });

  it('typing finds a project on another host, which says where it is, and choosing it changes the host', async () => {
    await render();
    el('button')!.click();
    await settle();
    await type('delt');
    expect(options().map((o) => o.textContent!.replace(/\s+/g, ' ').trim())).toEqual(['delta on build']);
    await key('Enter');
    expect(onselect).toHaveBeenCalledWith({ hostKey: FAR, project: 'repo:/w/delta' });
  });

  it('a host without the chosen project says so', async () => {
    const selected = { hostKey: 'local', project: 'repo:/w/beta' };
    await render({ selected });
    const select = el<HTMLSelectElement>('host')!;
    select.value = FAR;
    select.dispatchEvent(new Event('change', { bubbles: true }));
    expect(onselect).toHaveBeenCalledWith({ hostKey: FAR, project: '' });
  });

  it('a host that is away stays chosen and says so', async () => {
    await render({ hosts: [hosts[0], { ...hosts[1], reachable: false }], selected: { hostKey: FAR, project: '' } });
    expect(el<HTMLSelectElement>('host')!.value).toBe(FAR);
    expect(el('away')!.textContent).toContain('build is away');
  });

  it('says how many the daemon leaves out, and typing finds one with its folder', async () => {
    await render({ shape: 'inline', projects: [...projects, p('old-copy', { offered: false }), p('far-copy', { offered: false, hostKey: FAR })] });
    expect(options()).toHaveLength(3);
    expect(el('left-out')!.textContent).toContain('Hidden: 1 temporary, missing or agent folder.');
    await type('old-copy');
    expect(el('left-out')).toBeNull();
    expect(options()).toHaveLength(1);
    expect(options()[0].textContent).toContain('/w/old-copy');
  });

  it('inline: the list is there at once, Esc clears the text and then is left to the parent', async () => {
    await render({ shape: 'inline', hosts: [hosts[0]] });
    expect(el('host')).toBeNull();
    expect(options()).toHaveLength(3);
    await type('zzz');
    expect(el('empty')!.textContent).toContain('No project matches "zzz". One you open a terminal in is listed here.');
    expect(await key('Escape')).toBe(false);
    expect(options()).toHaveLength(3);
    expect(await key('Escape')).toBe(true);
  });
});
