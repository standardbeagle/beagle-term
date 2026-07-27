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
}

/** Props passed to every plugin widget component. */
export interface WidgetProps {
  data: Record<string, unknown>;
  api: PluginAPI;
}
