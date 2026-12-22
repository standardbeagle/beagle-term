import type { PluginManifest, PluginAPI } from '$lib/plugins/types';
import { createPluginAPI, disposePluginResources } from '$lib/plugins/api';
import { flushSync, type Component } from 'svelte';
import { on, send } from '$lib/stores/messages';

/** A loaded (or loading) widget component from a plugin. */
export interface LoadedWidget {
  /** The Svelte component constructor, or null while loading / on error. */
  component: Component | null;
  loading: boolean;
  error: string | null;
  pluginName: string;
}

/**
 * Store for managing plugin registration and dynamic widget loading.
 * Uses Svelte 5 runes for reactive state management.
 */
function createPluginRegistry() {
  let plugins = $state<Map<string, PluginManifest>>(new Map());
  let widgets = $state<Map<string, LoadedWidget>>(new Map());
  let pluginAPIs = $state<Map<string, PluginAPI>>(new Map());

  const registeredPluginNames = $derived(Array.from(plugins.keys()));
  const registeredWidgetKinds = $derived(Array.from(widgets.keys()));

  /** Per-plugin generation, bumped on every state change. Plain Map: never read reactively. */
  const generations = new Map<string, number>();
  const generationOf = (name: string) => generations.get(name) ?? 0;
  const bumpGeneration = (name: string) => generations.set(name, generationOf(name) + 1);

  /**
   * Register a plugin from its manifest.
   * Creates a namespaced API and sets up widget entries (not yet loaded).
   */
  function registerPlugin(manifest: PluginManifest) {
    if (plugins.has(manifest.name)) {
      unregisterPlugin(manifest.name);
    }
    bumpGeneration(manifest.name);

    const newPlugins = new Map(plugins);
    newPlugins.set(manifest.name, manifest);
    plugins = newPlugins;

    const newAPIs = new Map(pluginAPIs);
    newAPIs.set(manifest.name, createPluginAPI(manifest.name));
    pluginAPIs = newAPIs;

    if (manifest.enabled) {
      const newWidgets = new Map(widgets);
      for (const kind of Object.keys(manifest.widgets)) {
        newWidgets.set(kind, {
          component: null,
          loading: false,
          error: null,
          pluginName: manifest.name,
        });
      }
      widgets = newWidgets;
    }
  }

  /**
   * Unregister a plugin and remove all its widget entries.
   */
  function unregisterPlugin(name: string) {
    const manifest = plugins.get(name);
    if (!manifest) return;
    bumpGeneration(name);
    disposePluginResources(name);

    const newWidgets = new Map(widgets);
    for (const kind of Object.keys(manifest.widgets)) {
      newWidgets.delete(kind);
    }
    widgets = newWidgets;

    const newPlugins = new Map(plugins);
    newPlugins.delete(name);
    plugins = newPlugins;

    const newAPIs = new Map(pluginAPIs);
    newAPIs.delete(name);
    pluginAPIs = newAPIs;
  }

  /**
   * Enable a previously registered plugin, making its widgets available.
   */
  function enablePlugin(name: string) {
    const manifest = plugins.get(name);
    if (!manifest || manifest.enabled) return;
    bumpGeneration(name);

    const updated = { ...manifest, enabled: true };
    plugins = new Map(plugins).set(name, updated);

    const newWidgets = new Map(widgets);
    for (const kind of Object.keys(updated.widgets)) {
      if (!newWidgets.has(kind)) {
        newWidgets.set(kind, {
          component: null,
          loading: false,
          error: null,
          pluginName: name,
        });
      }
    }
    widgets = newWidgets;
  }

  /**
   * Disable a plugin, removing its widget entries.
   */
  function disablePlugin(name: string) {
    const manifest = plugins.get(name);
    if (!manifest) return;
    bumpGeneration(name);

    disposePluginResources(name);
    const updated = { ...manifest, enabled: false };
    plugins = new Map(plugins).set(name, updated);

    const newWidgets = new Map(widgets);
    for (const kind of Object.keys(updated.widgets)) {
      newWidgets.delete(kind);
    }
    widgets = newWidgets;
  }

  /**
   * Check if a plugin provides a widget for the given kind.
   * Returns the LoadedWidget entry or null.
   */
  function getWidget(kind: string): LoadedWidget | null {
    return widgets.get(kind) ?? null;
  }

  /**
   * Get the PluginAPI instance for a plugin by name.
   */
  function getPluginAPI(pluginName: string): PluginAPI | null {
    return pluginAPIs.get(pluginName) ?? null;
  }

  /**
   * Dynamically import the ES module for a widget kind.
   * The module must have a default export that is a Svelte component.
   */
  async function loadWidgetComponent(kind: string): Promise<void> {
    const entry = widgets.get(kind);
    if (!entry) return;
    if (entry.component || entry.loading) return;

    const manifest = plugins.get(entry.pluginName);
    if (!manifest) return;

    const widgetMeta = manifest.widgets[kind];
    if (!widgetMeta) return;

    widgets = new Map(widgets).set(kind, { ...entry, loading: true, error: null });

    // Any register/unregister/enable/disable of this plugin while the import is in flight bumps
    // the generation; a result that arrives under an older one belongs to a plugin state that no
    // longer exists and must not write back (it would resurrect a disabled widget).
    const generation = generationOf(entry.pluginName);
    const isStale = () => generationOf(entry.pluginName) !== generation;

    try {
      const module = await import(/* @vite-ignore */ widgetMeta.component);
      if (isStale()) return;
      const component = module.default;

      if (!component) {
        throw new Error(`Module at ${widgetMeta.component} has no default export`);
      }

      widgets = new Map(widgets).set(kind, {
        component,
        loading: false,
        error: null,
        pluginName: entry.pluginName,
      });
    } catch (err) {
      if (isStale()) return;
      const message = err instanceof Error ? err.message : String(err);
      widgets = new Map(widgets).set(kind, {
        component: null,
        loading: false,
        error: `Failed to load widget "${kind}": ${message}`,
        pluginName: entry.pluginName,
      });
    }
  }

  /**
   * Make the registry match a `plugins:list:result`: unregister plugins that are gone, register
   * the rest. Re-registering resets a plugin's widget entries, which is also what a refresh wants.
   */
  function syncPlugins(list: PluginManifest[]) {
    const incoming = new Set(list.map((p) => p.name));
    for (const name of Array.from(plugins.keys())) {
      if (!incoming.has(name)) unregisterPlugin(name);
    }
    for (const p of list) {
      registerPlugin(p);
    }
  }

  let unsubscribe: Array<() => void> = [];

  /**
   * Bootstrap from app startup so plugin widgets resolve without the Plugins panel ever being
   * opened. The panel only displays the list; this owns registration.
   */
  function initialize() {
    cleanup();
    unsubscribe = [
      on<{ plugins: PluginManifest[] }>('plugins:list:result', (payload) => {
        syncPlugins(payload.plugins);
        flushSync();
      }),
      // Switched in Settings → Add-ons or in the Plugins panel: the registry follows what the backend did, whoever asked.
      on<{ name: string; success: boolean }>('plugins:enable:result', (p) => {
        if (p.success) enablePlugin(p.name);
        flushSync();
      }),
      on<{ name: string; success: boolean }>('plugins:disable:result', (p) => {
        if (p.success) disablePlugin(p.name);
        flushSync();
      }),
    ];
    send('plugins:list', {});
  }

  function cleanup() {
    for (const undo of unsubscribe) undo();
    unsubscribe = [];
  }

  return {
    initialize,
    cleanup,
    syncPlugins,
    get plugins() {
      return plugins;
    },
    get registeredPluginNames() {
      return registeredPluginNames;
    },
    get registeredWidgetKinds() {
      return registeredWidgetKinds;
    },
    registerPlugin,
    unregisterPlugin,
    enablePlugin,
    disablePlugin,
    getWidget,
    getPluginAPI,
    loadWidgetComponent,
  };
}

export const pluginRegistry = createPluginRegistry();
