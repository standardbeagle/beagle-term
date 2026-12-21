<!--
  Settings → Add-ons (docs/features/addons.md): programs that start with each host's session server and keep running —
  a status-bar feed, a watcher. Each host keeps its own list in its addons.kdl and owns the lifecycle: starts each once,
  restarts a crashed one after a growing wait, stops it after three crashes in ten minutes. This page lists what every
  connected host answers, with a switch, the state, the last error and the last output; `bctl addon` does the same.
-->
<script lang="ts">
  import { onMount } from 'svelte';
  import SettingGroup from './kit/SettingGroup.svelte';
  import Switch from './kit/Switch.svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';

  interface Addon {
    name: string;
    command: string;
    host: string;
    enabled: boolean;
    service: boolean;
    state: string;
    processId?: string | null;
    retryAt?: string | null;
    lastError?: string | null;
    lastErrorAt?: string | null;
    lastOutput?: string | null;
    recentCrashes?: number;
  }
  interface Host {
    via: string | null;
    key: string | null;
    hostLabel?: string;
    addons: Addon[];
    problems: string[];
    path: string | null;
    error: string | null;
  }

  let hosts = $state<Host[]>([]);
  let loaded = $state(false);
  let busy = $state<string | null>(null);

  const STATE_LABEL: Record<string, string> = {
    pending: 'Starting',
    running: 'Running',
    backoff: 'Crashed, starting again soon',
    'crash-loop': 'Stopped: kept crashing',
    missing: 'Command not found',
    waiting: 'Waiting for the server',
    disabled: 'Off',
    'other-host': 'Runs on another machine',
  };
  const TROUBLE = new Set(['backoff', 'crash-loop', 'missing']);

  function targets(): Pick<Host, 'via' | 'key' | 'hostLabel'>[] {
    const out: Pick<Host, 'via' | 'key' | 'hostLabel'>[] = [{ via: null, key: null }];
    const seen = new Set<string>();
    for (const sm of sessionManagerStore.sessionManagers.values()) {
      if (!sm.connectionKey || sm.connectionKey === 'local' || sm.state !== 'connected' || seen.has(sm.connectionKey)) continue;
      seen.add(sm.connectionKey);
      out.push({ via: sm.id, key: sm.connectionKey, hostLabel: sm.hostLabel });
    }
    return out;
  }

  async function refresh() {
    hosts = await Promise.all(targets().map(async (t): Promise<Host> => {
      const r = await tryRequest<{ addons?: Addon[]; problems?: string[]; path?: string }>('addon:list',
        t.via ? { sessionManagerId: t.via } : {});
      if (!r.ok) return { ...t, addons: [], problems: [], path: null, error: r.error.message };
      return {
        ...t,
        addons: Array.isArray(r.value.addons) ? r.value.addons : [],
        problems: Array.isArray(r.value.problems) ? r.value.problems : [],
        path: r.value.path ?? null,
        error: null,
      };
    }));
    loaded = true;
  }

  async function act(host: Host, addon: Addon, type: 'addon:enable' | 'addon:disable' | 'addon:restart') {
    busy = `${host.via ?? ''}/${addon.name}`;
    const r = await tryRequest(type, { name: addon.name, ...(host.via ? { sessionManagerId: host.via } : {}) });
    busy = null;
    if (r.ok) await refresh();
    else hosts = hosts.map((h) => (h.via === host.via ? { ...h, error: r.error.message } : h));
  }

  onMount(() => {
    void refresh();
    // The states move on their own (a crash, a restart after its wait): keep the page current while it is open.
    const timer = setInterval(() => void refresh(), 5000);
    return () => clearInterval(timer);
  });

  const none = $derived(loaded && hosts.every((h) => h.addons.length === 0 && h.problems.length === 0 && !h.error));
  const localPath = $derived(hosts.find((h) => h.via === null)?.path ?? null);
</script>

<SettingGroup
  title="Add-ons"
  description="Programs that start with each host's session server and keep running, like a status-bar feed. Each starts once (a copy still running after a restart or update is kept, never doubled), is started again after a crash, and is stopped after three crashes in ten minutes."
>
  <div class="addons" data-testid="addons-settings">
    {#if none}
      <p class="empty">
        No add-ons yet. In a terminal: <code>bctl addon add &lt;name&gt; -- &lt;command&gt; [args…]</code>{#if localPath}, or edit <code>{localPath}</code>{/if}.
      </p>
    {/if}
    {#each hosts as host (host.via ?? '')}
      {#if host.addons.length || host.problems.length || host.error}
        {#if hosts.length > 1}<h4>{hostLabelOf(host.key, host.hostLabel)}</h4>{/if}
        {#if host.error}<p class="error" role="alert">{host.error}</p>{/if}
        {#each host.problems as problem, i (i)}
          <p class="error" data-testid="addon-problem">{problem}</p>
        {/each}
        {#each host.addons as addon (addon.name)}
          {@const id = `${host.via ?? ''}/${addon.name}`}
          <div class="addon" data-testid="addon-row" data-name={addon.name} data-state={addon.state}>
            <div class="head">
              <span class="name">{addon.name}</span>
              <span class="state" class:trouble={TROUBLE.has(addon.state)} data-testid="addon-state">
                {STATE_LABEL[addon.state] ?? addon.state}{#if addon.state === 'backoff' && addon.retryAt} (at {new Date(addon.retryAt).toLocaleTimeString()}){/if}
              </span>
              <span class="actions">
                {#if addon.enabled && addon.state !== 'other-host'}
                  <button type="button" class="sk-btn" disabled={busy !== null} aria-label="Restart {addon.name}"
                    onclick={() => void act(host, addon, 'addon:restart')}>Restart</button>
                {/if}
                <Switch checked={addon.enabled} label="{addon.name} on" onChange={(on) => {
                  if (busy === null) void act(host, addon, on ? 'addon:enable' : 'addon:disable');
                }} />
              </span>
            </div>
            <code class="command">{addon.command}</code>
            {#if addon.lastError}
              <p class="last-error" data-testid="addon-error">
                Last error: {addon.lastError}{#if addon.lastErrorAt} <small>({new Date(addon.lastErrorAt).toLocaleString()})</small>{/if}
              </p>
            {/if}
            {#if addon.lastOutput && TROUBLE.has(addon.state)}
              <pre class="output">{addon.lastOutput}</pre>
            {/if}
            {#if busy === id}<small class="busy">Working…</small>{/if}
          </div>
        {/each}
      {/if}
    {/each}
  </div>
</SettingGroup>

<style>
  .addons { display: flex; flex-direction: column; gap: 10px; width: 100%; }
  .addons h4 { margin: 6px 0 0; font-size: 0.86em; }
  .empty, .busy, small { color: var(--fg-secondary); margin: 0; }
  .error, .last-error { color: var(--intent-error); margin: 0; overflow-wrap: anywhere; }
  .addon { display: flex; flex-direction: column; gap: 4px; padding: 8px 0; border-top: 1px solid var(--border-subtle, transparent); }
  .head { display: grid; grid-template-columns: minmax(0, auto) minmax(0, 1fr) auto; gap: 10px; align-items: center; }
  .name { font-weight: 600; }
  .state { font-size: 0.86em; color: var(--fg-secondary); }
  .state.trouble { color: var(--intent-warning, var(--intent-error)); }
  .actions { display: inline-flex; gap: 8px; align-items: center; }
  .command { overflow-wrap: anywhere; font-size: 0.86em; }
  .output { margin: 0; max-height: 10em; overflow: auto; font-size: 0.8em; white-space: pre-wrap; }
</style>
