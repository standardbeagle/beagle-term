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

const { copied } = vi.hoisted(() => ({ copied: [] as string[] }));
vi.mock('$lib/utils/terminal-copy', () => ({
  copyText: async (text: string) => { copied.push(text); return true; }
}));

import { mount, unmount, tick } from 'svelte';
import AcpSignInCard from './AcpSignInCard.svelte';
import { readSignIn } from '$lib/utils/acp-sign-in';

let mounted: Record<string, unknown> | null = null;
let host: HTMLElement | null = null;

function render(payload: unknown, onRetry?: () => void) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(AcpSignInCard as never, {
    target: host,
    props: { signIn: readSignIn(payload)!, ...(onRetry ? { onRetry } : {}) }
  }) as Record<string, unknown>;
  return host;
}

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
  copied.length = 0;
});

const q = (el: HTMLElement, id: string) => el.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;

describe('AcpSignInCard', () => {
  it('names the agent and the command, and copies it', async () => {
    const el = render({
      sessionId: 's', reason: 'auth-required', agentName: 'GitHub Copilot CLI', loginCommand: 'copilot login', methods: []
    });
    expect(q(el, 'acp-signin-title')?.textContent).toBe('GitHub Copilot CLI is signed out');
    expect(q(el, 'acp-signin-command')?.textContent).toBe('copilot login');
    expect(el.textContent).toContain('in a terminal, then Retry.');

    q(el, 'acp-signin-copy')!.click();
    await tick(); await Promise.resolve(); await tick();
    expect(copied).toEqual(['copilot login']);
    expect(q(el, 'acp-signin-copy')?.textContent).toBe('Copied');
  });

  it('falls back to the agent\'s own methods when no command is verified', () => {
    const el = render({
      sessionId: 's', reason: 'auth-required', agentName: 'Codex', loginCommand: null,
      methods: [{ id: 'chatgpt', name: 'ChatGPT', description: 'Sign in with ChatGPT' }, { id: 'key', name: 'API key' }]
    });
    expect(q(el, 'acp-signin-command')).toBeNull();
    expect(q(el, 'acp-signin-copy')).toBeNull();
    const items = [...q(el, 'acp-signin-methods')!.querySelectorAll('li')].map((li) => li.textContent);
    expect(items).toEqual(['Sign in with ChatGPT', 'API key']);
  });

  it('says only what the agent said when it refused the session', () => {
    const el = render({ sessionId: 's', reason: 'session-refused', agentName: 'opencode', methods: [] });
    expect(q(el, 'acp-signin-title')?.textContent).toBe('opencode could not start a session and did not say why. It may need you to sign in');
    expect(el.textContent).toContain('Sign it in from a terminal, then Retry.');
  });

  it('says that an agent without a model has probably lost its sign-in', () => {
    const el = render({ sessionId: 's', reason: 'no-models', agentName: 'Antigravity', loginCommand: 'agy', methods: [] });
    expect(q(el, 'acp-signin-title')?.textContent).toBe('Antigravity has no model to work with. Its sign-in has probably expired');
    expect(q(el, 'acp-signin-command')?.textContent).toBe('agy');
  });

  it('Retry calls back; absent without a callback', () => {
    const onRetry = vi.fn();
    const el = render({ sessionId: 's', agentName: 'agy', loginCommand: 'agy', methods: [] }, onRetry);
    q(el, 'acp-signin-retry')!.click();
    expect(onRetry).toHaveBeenCalledOnce();
  });

  it('readSignIn is defensive about the payload', () => {
    expect(readSignIn(null)).toBeNull();
    const s = readSignIn({ methods: [{ name: 'no id' }, 7, { id: 'x' }], loginCommand: '  ' })!;
    expect(s.agentName).toBe('The agent');
    expect(s.loginCommand).toBeNull();
    expect(s.methods).toEqual([{ id: 'x', name: 'x', description: null }]);
  });
});
