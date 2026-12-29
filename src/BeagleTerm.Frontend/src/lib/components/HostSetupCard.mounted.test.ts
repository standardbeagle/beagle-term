// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL card; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({ openOverSsh: vi.fn(), installOnHost: vi.fn() }));
vi.mock('$lib/utils/host-install', () => h);

import { flushSync, mount, unmount } from 'svelte';
import HostSetupCard from './HostSetupCard.svelte';
import { connectFailedStatus, setupOf } from '$lib/utils/host-setup';

let mounted: ReturnType<typeof mount> | null = null;

function show(setup: Record<string, unknown>, onRetry = () => {}) {
  mounted = mount(HostSetupCard, { target: document.body, props: { setup: setup as never, host: 'srv01', onRetry } });
  flushSync();
  return document.querySelector('[data-testid="host-setup-card"]')!;
}

afterEach(() => {
  if (mounted) void unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
});

describe('a tab whose host needs setup', () => {
  it('says where the command runs and what it opens, and offers no terminal for an administrator command', () => {
    const onRetry = vi.fn();
    const card = show({
      kind: 'winrm',
      reason: 'this computer cannot verify it',
      command: "Set-Item WSMan:\\localhost\\Client\\TrustedHosts -Value 'srv01' -Concatenate -Force",
      runOn: 'this computer, in PowerShell as administrator',
      opens: 'this computer will send your sign-in to whatever answers at that name'
    }, onRetry);
    expect(card.textContent).toContain('Run this on this computer, in PowerShell as administrator');
    expect(card.textContent).toContain('whatever answers at that name');
    expect([...card.querySelectorAll('button')].map((b) => b.textContent)).toEqual(['Try again', 'Copy command']);
    card.querySelector<HTMLButtonElement>('[data-testid="host-setup-retry"]')!.click();
    expect(onRetry).toHaveBeenCalledOnce();
  });

  it('offers SSH where Mosh cannot be had', () => {
    const card = show({ kind: 'moshudpblocked', reason: 'nothing came back', advice: 'Open UDP.', sshUri: 'workspace://dev@srv01' });
    expect([...card.querySelectorAll('button')].map((b) => b.textContent)).toEqual(['Try again', 'Connect over SSH']);
    card.querySelector<HTMLButtonElement>('[data-testid="host-setup-ssh"]')!.click();
    expect(h.openOverSsh).toHaveBeenCalledWith('srv01', 'workspace://dev@srv01');
  });

  it('gives the advice when no command fixes it', () => {
    const card = show({ kind: 'musl', reason: 'it uses musl', advice: 'Use a glibc distribution.' });
    expect(card.textContent).toContain('Use a glibc distribution.');
    expect(card.querySelector('code')).toBeNull();
  });
});

describe('a failed connect', () => {
  it('reads "Setup needed" only when the backend said what is missing', () => {
    const typed = Object.assign(new Error('long sentence'), { payload: { setup: { kind: 'winrm', reason: 'WinRM is stopped' } } });
    expect(connectFailedStatus(typed)).toBe('Setup needed: WinRM is stopped');
    expect(connectFailedStatus(new Error('refused'))).toBe('Connection failed: refused');
    expect(setupOf({ payload: { setup: null } })).toBeUndefined();
  });
});
