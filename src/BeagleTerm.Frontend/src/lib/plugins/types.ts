/** Metadata for a single widget provided by a plugin. */
export interface PluginWidgetEntry {
  /** URL path to the ES module bundle exporting the Svelte component as default. */
  component: string;
  title: string;
  description: string;
}

/** Manifest describing a plugin and the widgets it provides. */
export interface PluginManifest {
  name: string;
  version: string;
  author: string;
  description: string;
  enabled: boolean;
  /** Map from widget kind string to widget entry metadata. */
  widgets: Record<string, PluginWidgetEntry>;
}

import type { CodeIntelClient, CodeTarget } from '$lib/stores/code-intel.svelte';
import type { SearchContext, SearchHit } from '$lib/utils/search-sources';
import type { PanelArgs, RefillRequest } from '$lib/stores/widget-refill';

export type { CodeIntelClient, CodeTarget, SearchContext, SearchHit, PanelArgs, RefillRequest };

/** A search source a plugin adds to the go-to overlay. Its id is namespaced to the plugin. */
export interface PluginSearchSource {
  id: string;
  label: string;
  minQueryLength?: number;
  requiresProject?: boolean;
  maxHits?: number;
  search(ctx: SearchContext): Promise<SearchHit[]> | SearchHit[];
}

/**
 * A widget-panel kind a plugin adds. Its component is the plugin's widget of the same kind (from
 * the manifest); it receives `data`, `client` (a code-intelligence or git client bound to the
 * panel's (session, root)), `connected`, `onData`, `onOpen` and `onSpawn`. A kind with `refill`
 * persists and restores like the built-in panels.
 */
export interface PluginPanelKind {
  kind: string;
  title: string;
  /** Which client the panel's binding gets. Default 'code'. */
  client?: 'code' | 'git';
  refill?(args: PanelArgs | null): RefillRequest | null;
  normalize?(value: Record<string, unknown>, args: PanelArgs | null): Record<string, unknown>;
  args?(data: Record<string, unknown>): PanelArgs | null;
}

/** API surface exposed to plugin widget components. */
export interface PluginAPI {
  /** Send a namespaced message to the backend. */
  send(type: string, payload: unknown): void;
  /** Subscribe to a namespaced message from the backend. Returns unsubscribe function. */
  on(type: string, handler: (payload: unknown) => void): () => void;
  /** Get current theme CSS custom property values. */
  getTheme(): Record<string, string>;
  /** Show a notification toast. */
  showNotification(severity: string, title: string, message: string): void;
  /**
   * A code-intelligence client bound to one project on one host. The plugin owns it (dispose when
   * done); every client still alive is disposed when the plugin is unregistered or disabled.
   */
  codeIntel(target: CodeTarget): CodeIntelClient;
  /** Add a go-to overlay search source. Returns its unregister; also undone with the plugin. */
  registerSearchSource(source: PluginSearchSource): () => void;
  /** Add a widget-panel kind. Returns its unregister; also undone with the plugin. */
  registerPanelKind(kind: PluginPanelKind): () => void;
}

/** Props passed to every plugin widget component. */
export interface WidgetProps {
  data: Record<string, unknown>;
  api: PluginAPI;
}
