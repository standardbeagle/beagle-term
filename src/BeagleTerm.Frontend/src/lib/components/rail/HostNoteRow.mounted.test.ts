// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL row; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, flushSync } from 'svelte';
import HostNoteRow from './HostNoteRow.svelte';
import { hostNote } from '$lib/utils/connection-summary';

const command = 'sudo apt-get update && sudo apt-get install -y libstdc++6';
let component: ReturnType<typeof mount> | null = null;

afterEach(() => {
  if (component) void unmount(component);
  component = null;
  document.body.innerHTML = '';
});

describe('the card of a host that needs setup', () => {
  it('says what is missing and the command, with Try again, Copy and Install', () => {
    const onAct = vi.fn();
    const note = hostNote('devbox', {
      state: 'failed',
      failureReason: 'hostsetupneeded',
      setup: { kind: 'missinglibrary', reason: 'libstdc++ is not installed', command, terminal: ['ssh', '-t', 'devbox', command] }
    })!;
    component = mount(HostNoteRow, {
      target: document.body,
      props: { note, rowKey: 'r', connectionKey: 'k', tabStop: true, posinset: 1, setsize: 1, onAct, onMenu: () => {} }
    });
    flushSync();

    const row = document.querySelector('[data-testid="host-note"]')!;
    expect(row.textContent).toContain('devbox needs setup');
    expect(row.textContent).toContain('libstdc++ is not installed');
    expect(row.textContent).not.toContain('unreachable');
    expect(row.querySelector('[data-testid="host-note-message"]')!.textContent).toContain(command);
    const acts = [...row.querySelectorAll<HTMLElement>('[data-act]')];
    expect(acts.map((a) => a.dataset.act)).toEqual(['reconnect', 'copy-command', 'install', 'diagnose']);
    expect(acts[0].textContent).toContain('Try again');
    acts[1].click();
    expect(onAct).toHaveBeenCalledWith('copy-command');
  });
});
