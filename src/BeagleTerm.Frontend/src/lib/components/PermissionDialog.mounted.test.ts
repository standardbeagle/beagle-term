// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, flushSync } from 'svelte';
import PermissionDialog from './PermissionDialog.svelte';
import type { ClaudePermissionRequest } from '$lib/utils/claude-messages';

let mounted: ReturnType<typeof mount> | null = null;
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
});

function render(request: ClaudePermissionRequest) {
  const handlers = { onApprove: vi.fn(), onAlwaysAllow: vi.fn(), onDeny: vi.fn() };
  const target = document.createElement('div');
  document.body.appendChild(target);
  mounted = mount(PermissionDialog, { target, props: { request, ...handlers } });
  flushSync();
  return { target, ...handlers };
}

const base: ClaudePermissionRequest = { tool: 'Bash', requestId: 'r', input: { command: 'touch x' }, description: 'touch x' };

describe('PermissionDialog', () => {
  it('offers Always allow when the CLI suggested a rule, naming what it covers', () => {
    const { target, onAlwaysAllow } = render({
      ...base,
      sessionGrants: [{ type: 'addRules', behavior: 'allow', rules: [{ toolName: 'Bash', ruleContent: 'touch x' }], destination: 'session' }]
    });
    const always = target.querySelector<HTMLButtonElement>('[data-testid="permission-always"]')!;
    expect(always.title).toContain('Bash(touch x)');
    always.click();
    expect(onAlwaysAllow).toHaveBeenCalled();
  });

  it('has no Always allow when there is nothing to grant', () => {
    const { target } = render(base);
    expect(target.querySelector('[data-testid="permission-always"]')).toBeNull();
  });
});
