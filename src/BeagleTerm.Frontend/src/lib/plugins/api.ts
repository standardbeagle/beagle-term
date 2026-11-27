import { send, on } from '$lib/stores/messages';
import { notificationStore } from '$lib/stores/notifications.svelte';
import type { NotificationSeverity } from '$lib/types/notification-types';
import type { PluginAPI, PluginPanelKind, PluginSearchSource } from './types';
import { createCodeIntelClient } from '$lib/stores/code-intel.svelte';
import { createGitClient } from '$lib/stores/git';
import { registerSearchSource } from '$lib/utils/search-sources';
import { panelKinds } from '$lib/stores/widget-panel-kinds.svelte';

/** What each plugin has registered or opened, undone together when it goes away. */
const resources = new Map<string, Set<() => void>>();

function track(pluginName: string, undo: () => void): () => void {
  let set = resources.get(pluginName);
  if (!set) resources.set(pluginName, (set = new Set()));
  let done = false;
  const once = () => {
    if (done) return;
    done = true;
    set!.delete(once);
    undo();
  };
  set.add(once);
  return once;
}

/**
 * Undo everything a plugin registered through its API: search sources, panel kinds, and code
 * clients it never disposed. Called when the plugin is unregistered or disabled.
 */
export function disposePluginResources(pluginName: string): void {
  const set = resources.get(pluginName);
  if (!set) return;
  resources.delete(pluginName);
  for (const undo of [...set]) {
    try { undo(); } catch { /* one plugin's teardown must not stop the rest */ }
  }
}

async function loadPluginPanelComponent(kind: string) {
  // Dynamic: the plugin registry imports this module.
  const { pluginRegistry } = await import('$lib/stores/plugins.svelte');
  await pluginRegistry.loadWidgetComponent(kind);
  const entry = pluginRegistry.getWidget(kind);
  if (!entry?.component) throw new Error(entry?.error ?? `Plugin widget "${kind}" is not available`);
  return { default: entry.component };
}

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
        accentColor: style.getPropertyValue('--accent'),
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
    },

    codeIntel(target) {
      const client = createCodeIntelClient({ sessionManagerId: target.sessionManagerId, root: target.root });
      const untrack = track(pluginName, () => client.dispose());
      const dispose = client.dispose.bind(client);
      // A client the plugin disposes itself stops being tracked.
      return Object.assign(client, { dispose() { dispose(); untrack(); } });
    },

    registerSearchSource(source: PluginSearchSource) {
      const unregister = registerSearchSource({
        ...source,
        id: `plugin:${pluginName}:${source.id}`,
        owner: pluginName,
        search: (ctx) => source.search(ctx)
      });
      return track(pluginName, unregister);
    },

    registerPanelKind(def: PluginPanelKind) {
      const unregister = panelKinds.register({
        kind: def.kind,
        title: def.title,
        owner: pluginName,
        createClient: def.client === 'git'
          ? (target) => createGitClient(target)
          : (target) => createCodeIntelClient({ sessionManagerId: target.sessionManagerId, root: target.repoPath }),
        load: () => loadPluginPanelComponent(def.kind),
        refill: def.refill,
        normalize: def.normalize,
        args: def.args
      });
      return track(pluginName, unregister);
    }
  };
}
