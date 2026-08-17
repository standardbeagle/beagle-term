import { send, on } from '$lib/stores/messages';
import { notificationStore } from '$lib/stores/notifications.svelte';
import type { NotificationSeverity } from '$lib/types/notification-types';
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
      // Shown locally. This used to `send('notification:show', ...)`, which no handler has ever
      // registered — a plugin's notifications went nowhere, silently. A round trip was never
      // needed either: the toast is frontend state, so asking the backend to ask the frontend to
      // render it added a hop and a failure mode for nothing.
      //
      // Unknown severities fall back to 'info' rather than being dropped: a plugin is third-party
      // input, and losing the message is worse than showing it with the wrong colour.
      const allowed: NotificationSeverity[] = ['info', 'success', 'warning', 'error', 'inputRequired'];
      const resolved = (allowed as string[]).includes(severity)
        ? (severity as NotificationSeverity)
        : 'info';
      notificationStore.showToast(title, message, resolved);
    }
  };
}
