import { send, on } from '$lib/stores/messages';
import type { PluginAPI } from './types';

/**
 * Create a namespaced API for a plugin.
 * Messages are prefixed with `plugin:<pluginName>:` so plugins
 * cannot accidentally collide with core message types.
 */
export function createPluginAPI(pluginName: string): PluginAPI {
  return {
    send(type: string, payload: unknown) {
      send(`plugin:${pluginName}:${type}`, payload);
    },

    on(type: string, handler: (payload: unknown) => void): () => void {
      return on(`plugin:${pluginName}:${type}`, handler);
    },

    getTheme(): Record<string, string> {
      const style = getComputedStyle(document.documentElement);
      return {
        bgPrimary: style.getPropertyValue('--bg-primary'),
        bgSecondary: style.getPropertyValue('--bg-secondary'),
        fgPrimary: style.getPropertyValue('--fg-primary'),
        fgMuted: style.getPropertyValue('--fg-muted'),
        borderColor: style.getPropertyValue('--border-color'),
        accentColor: style.getPropertyValue('--accent-color'),
      };
    },

    showNotification(severity: string, title: string, message: string) {
      send('notification:show', { severity, title, message });
    }
  };
}
