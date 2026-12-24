import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const { handlers, mockSend, mockToast, mockApply } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  mockToast: vi.fn(),
  mockApply: vi.fn()
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));
vi.mock('$lib/stores/notifications.svelte', () => ({
  notificationStore: { record: () => ({}), showToast: (...a: unknown[]) => mockToast(...a) }
}));
vi.mock('$lib/theme/theme.svelte', () => ({ themeStore: { setMode: vi.fn() } }));
vi.mock('$lib/theme/typography.svelte', () => ({
  typographyStore: { apply: (...a: unknown[]) => mockApply(...a) }
}));

import { settingsStore } from './settings.svelte';

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

/** Correlated `ui:pref:get` requests, keyed by pref key. */
function gets(): Map<string, string> {
  const out = new Map<string, string>();
  for (const [type, p] of mockSend.mock.calls) {
    if (type === 'ui:pref:get') out.set(p.key, p.correlationId);
  }
  return out;
}

const flush = () => vi.advanceTimersByTimeAsync(0);

beforeEach(() => {
  vi.useFakeTimers();
  mockSend.mockClear();
  mockToast.mockClear();
  mockApply.mockClear();
  settingsStore.cleanup();
});

afterEach(() => {
  settingsStore.cleanup();
  vi.useRealTimers();
});

describe('settingsStore initial load', () => {
  it('keeps default typography when stored sizes are absent', async () => {
    settingsStore.initialize();
    for (const [key, id] of gets()) {
      emit('ui:pref:value', { key, value: null, correlationId: id });
    }
    await flush();
    expect(settingsStore.loaded).toBe(true);
    expect(settingsStore.typography.uiSize).toBe(14);
    expect(settingsStore.typography.terminalSize).toBe(14);
    expect(settingsStore.typography.terminalLineHeight).toBe(1);
  });

  it('settles a failed key with its default so writes resume', async () => {
    settingsStore.initialize();
    const all = [...gets()];
    expect(all.length).toBeGreaterThan(1);
    const [[, failedId], ...rest] = all;
    for (const [key, id] of rest) emit('ui:pref:value', { key, value: null, correlationId: id });
    await flush();
    expect(settingsStore.loaded).toBe(false);

    emit('ui:pref:error', { error: 'boom', correlationId: failedId });
    await flush();
    expect(settingsStore.loaded).toBe(true);
    expect(mockToast).toHaveBeenCalledTimes(1);

    settingsStore.setInputPosition('top');
    expect(mockSend).toHaveBeenCalledWith('ui:pref:set', expect.objectContaining({ value: 'top' }));
  });

  it('settles a key whose reply never comes after the silence deadline', async () => {
    settingsStore.initialize();
    await vi.advanceTimersByTimeAsync(11_000);
    expect(settingsStore.loaded).toBe(true);
  });

  it('defaults the clipboard to write-allow / read-ask, loads stored policies, and ignores junk', async () => {
    settingsStore.initialize();
    expect([settingsStore.clipboardWrite, settingsStore.clipboardRead]).toEqual(['allow', 'ask']);
    const stored: Record<string, string> = {
      'settings.clipboard.write': 'deny',
      'settings.clipboard.read': 'ALLOW' // wrong case is not a policy: keep the safe default
    };
    for (const [key, id] of gets()) {
      emit('ui:pref:value', { key, value: stored[key] ?? null, correlationId: id });
    }
    await flush();
    expect(settingsStore.clipboardWrite).toBe('deny');
    expect(settingsStore.clipboardRead).toBe('ask');

    settingsStore.setClipboardRead('allow');
    expect(mockSend).toHaveBeenCalledWith('ui:pref:set', { key: 'settings.clipboard.read', value: 'allow' });
  });

  it("defaults Claude Code to fullscreen, loads a stored renderer, ignores junk, and persists a change", async () => {
    settingsStore.initialize();
    expect(settingsStore.claudeTui).toBe('fullscreen');
    for (const [key, id] of gets()) {
      emit('ui:pref:value', { key, value: key === 'settings.claude.tui' ? 'classic' : null, correlationId: id });
    }
    await flush();
    expect(settingsStore.claudeTui).toBe('classic');

    settingsStore.setClaudeThreads('auto');
    expect(mockSend).toHaveBeenCalledWith('ui:pref:set', { key: 'settings.claude.threads', value: 'auto' });

    expect(settingsStore.claudeThreadHint).toBe(false);
    settingsStore.setClaudeThreadHint(true);
    expect(mockSend).toHaveBeenCalledWith('ui:pref:set', { key: 'settings.claude.threadHint', value: '1' });
    settingsStore.setClaudeThreadHint(false);

    settingsStore.setClaudeTui('off');
    expect(settingsStore.claudeTui).toBe('off');
    expect(mockSend).toHaveBeenCalledWith('ui:pref:set', { key: 'settings.claude.tui', value: 'off' });
  });

  it('defaults the smart cd to on, loads a stored mode, ignores junk, and persists a change', async () => {
    settingsStore.initialize();
    expect(settingsStore.smartCd).toBe('on');
    for (const [key, id] of gets()) {
      emit('ui:pref:value', { key, value: key === 'settings.console.smartCd' ? 'zoxide' : null, correlationId: id });
    }
    await flush();
    expect(settingsStore.smartCd).toBe('zoxide');

    settingsStore.setSmartCd('off');
    expect(settingsStore.smartCd).toBe('off');
    expect(mockSend).toHaveBeenCalledWith('ui:pref:set', { key: 'settings.console.smartCd', value: 'off' });
  });

  it('tile title templates: the defaults, stored ones loaded, a change persisted, empty back to the default', async () => {
    settingsStore.setTileTitle('terminal', '');
    settingsStore.setTileTitle('shell', '');
    settingsStore.initialize();
    expect(settingsStore.tileTitleTerminal).toBe('{project} {title} {agent} {branch} {host}');
    expect(settingsStore.tileTitleShell).toBe('{name} {host}');
    const stored: Record<string, string> = {
      'settings.tileTitle.terminal': '{*branch} · {project}',
      'settings.tileTitle.shell': '   ' // blank is not a template: the default
    };
    for (const [key, id] of gets()) emit('ui:pref:value', { key, value: stored[key] ?? null, correlationId: id });
    await flush();
    expect(settingsStore.tileTitleTerminal).toBe('{*branch} · {project}');
    expect(settingsStore.tileTitleShell).toBe('{name} {host}');

    settingsStore.setTileTitle('shell', '{name} {cwd} {host}');
    expect(mockSend).toHaveBeenCalledWith('ui:pref:set', { key: 'settings.tileTitle.shell', value: '{name} {cwd} {host}' });
    settingsStore.setTileTitle('terminal', '');
    expect(settingsStore.tileTitleTerminal).toBe('{project} {title} {agent} {branch} {host}');
    expect(mockSend).toHaveBeenCalledWith('ui:pref:set', { key: 'settings.tileTitle.terminal', value: '{project} {title} {agent} {branch} {host}' });
    settingsStore.setTileTitle('shell', '');
  });

  it('loads the default /acp permission level, ignores junk, and persists a change', async () => {
    settingsStore.setAcpPermissionDefault('ask');
    settingsStore.initialize();
    for (const [key, id] of gets()) {
      emit('ui:pref:value', { key, value: key === 'settings.agents.acpPermission' ? 'accept-edits' : null, correlationId: id });
    }
    await flush();
    expect(settingsStore.acpPermissionDefault).toBe('accept-edits');

    settingsStore.setAcpPermissionDefault('allow-all');
    expect(mockSend).toHaveBeenCalledWith('ui:pref:set', { key: 'settings.agents.acpPermission', value: 'allow-all' });

    settingsStore.cleanup();
    mockSend.mockClear();
    settingsStore.initialize();
    for (const [key, id] of gets()) {
      emit('ui:pref:value', { key, value: key === 'settings.agents.acpPermission' ? 'yolo' : null, correlationId: id });
    }
    await flush();
    expect(settingsStore.acpPermissionDefault).toBe('ask');
  });

  it('keeps the renderer default when the stored value is not one', async () => {
    settingsStore.setClaudeTui('fullscreen');
    settingsStore.initialize();
    for (const [key, id] of gets()) {
      emit('ui:pref:value', { key, value: key === 'settings.claude.tui' ? 'Fullscreen!' : null, correlationId: id });
    }
    await flush();
    expect(settingsStore.claudeTui).toBe('fullscreen');
  });

  it('ignores a reply that carries another request\'s id', async () => {
    settingsStore.initialize();
    emit('ui:pref:value', { key: 'settings.debug.diagnostics', value: '1', correlationId: 'other' });
    await flush();
    expect(settingsStore.debugDiagnostics).toBe(false);
  });
});