import { describe, it, expect, vi, beforeEach } from 'vitest';

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => {
      handlers.get(type)?.delete(handler);
    };
  }),
  // The plugin API reaches rpc.ts (code-intelligence clients), which needs these at import.
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

vi.mock('$lib/stores/notifications.svelte', () => ({ notificationStore: {} }));

import { pluginRegistry } from './plugins.svelte';
import type { PluginManifest } from '$lib/plugins/types';

// registeredPluginNames is a $derived, which does not recompute outside an effect under the
// server build vitest resolves; read the source map directly.
const names = () => Array.from(pluginRegistry.plugins.keys());

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

const MODULE_URL = 'data:text/javascript,export default { marker: 1 }';

function manifest(name: string, enabled = true, component = MODULE_URL): PluginManifest {
  return {
    name,
    version: '1.0.0',
    author: '',
    description: '',
    enabled,
    widgets: { [`${name}-kind`]: { component, title: 't', description: 'd' } }
  } as PluginManifest;
}

beforeEach(() => {
  pluginRegistry.cleanup();
  for (const name of [...names()]) pluginRegistry.unregisterPlugin(name);
  handlers.clear();
  mockSend.mockClear();
});

describe('plugin registry bootstrap', () => {
  it('requests the list at initialize and registers it without any panel', () => {
    pluginRegistry.initialize();

    expect(mockSend).toHaveBeenCalledWith('plugins:list', {});

    emit('plugins:list:result', { plugins: [manifest('a'), manifest('b', false)] });

    expect(names().sort()).toEqual(['a', 'b']);
    expect(pluginRegistry.getWidget('a-kind')).not.toBeNull();
    expect(pluginRegistry.getWidget('b-kind')).toBeNull(); // disabled: no widget entry
  });

  it('drops plugins missing from a later list', () => {
    pluginRegistry.initialize();
    emit('plugins:list:result', { plugins: [manifest('a'), manifest('b')] });
    emit('plugins:list:result', { plugins: [manifest('b')] });

    expect(names()).toEqual(['b']);
    expect(pluginRegistry.getWidget('a-kind')).toBeNull();
  });

  it('stops listening after cleanup', () => {
    pluginRegistry.initialize();
    pluginRegistry.cleanup();
    emit('plugins:list:result', { plugins: [manifest('a')] });

    expect(names()).toEqual([]);
  });
});

describe('stale import generation guard', () => {
  it('loads a component when nothing changed during the import', async () => {
    pluginRegistry.registerPlugin(manifest('a'));

    await pluginRegistry.loadWidgetComponent('a-kind');

    const w = pluginRegistry.getWidget('a-kind');
    expect(w?.component).toEqual({ marker: 1 });
    expect(w?.loading).toBe(false);
  });

  it('does not resurrect a widget disabled while its import was in flight', async () => {
    pluginRegistry.registerPlugin(manifest('a'));

    const pending = pluginRegistry.loadWidgetComponent('a-kind');
    pluginRegistry.disablePlugin('a'); // runs before the import resolves
    await pending;

    expect(pluginRegistry.getWidget('a-kind')).toBeNull();
  });

  it('does not resurrect a widget unregistered while its import was in flight', async () => {
    pluginRegistry.registerPlugin(manifest('a'));

    const pending = pluginRegistry.loadWidgetComponent('a-kind');
    pluginRegistry.unregisterPlugin('a');
    await pending;

    expect(pluginRegistry.getWidget('a-kind')).toBeNull();
    expect(names()).toEqual([]);
  });

  it('discards a stale import after disable then re-enable, leaving the entry reloadable', async () => {
    pluginRegistry.registerPlugin(manifest('a'));

    const pending = pluginRegistry.loadWidgetComponent('a-kind');
    pluginRegistry.disablePlugin('a');
    pluginRegistry.enablePlugin('a');
    await pending;

    const afterStale = pluginRegistry.getWidget('a-kind');
    expect(afterStale?.component).toBeNull();
    expect(afterStale?.loading).toBe(false);

    await pluginRegistry.loadWidgetComponent('a-kind');
    expect(pluginRegistry.getWidget('a-kind')?.component).toEqual({ marker: 1 });
  });

  it('does not write a stale load error back either', async () => {
    pluginRegistry.registerPlugin(manifest('a', true, 'data:text/javascript,throw new Error("boom")'));

    const pending = pluginRegistry.loadWidgetComponent('a-kind');
    pluginRegistry.disablePlugin('a');
    await pending;

    expect(pluginRegistry.getWidget('a-kind')).toBeNull();
  });
});
