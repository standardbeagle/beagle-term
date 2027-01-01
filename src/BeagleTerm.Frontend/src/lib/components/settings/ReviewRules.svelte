<script lang="ts">
  /**
   * The user's standing answers to what agents ask leave for — "always allow", "always ask" — on every host this window is
   * connected to, each removable. They are kept on the host whose agents they are about; this only lists them.
   */
  import { onMount } from 'svelte';
  import SettingRow from './kit/SettingRow.svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';

  interface Rule { id: string; project: string; subject: string; answer: 'allow' | 'ask' }
  interface Host { via: string | null; key: string | null; hostLabel?: string; rules: Rule[]; error: string | null }

  let hosts = $state<Host[]>([]);
  let loaded = $state(false);
  let removing = $state<string | null>(null);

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
      const r = await tryRequest<{ rules?: Rule[] }>('acp:reviewRules', t.via ? { sessionManagerId: t.via } : {});
      return { ...t, rules: r.ok && Array.isArray(r.value.rules) ? r.value.rules : [], error: r.ok ? null : r.error.message };
    }));
    loaded = true;
  }

  async function remove(host: Host, rule: Rule) {
    removing = rule.id;
    const r = await tryRequest('acp:removeReviewRule', { id: rule.id, ...(host.via ? { sessionManagerId: host.via } : {}) });
    removing = null;
    if (r.ok) await refresh();
    else hosts = hosts.map((h) => (h.via === host.via ? { ...h, error: r.error.message } : h));
  }

  onMount(() => void refresh());
  const none = $derived(loaded && hosts.every((h) => h.rules.length === 0 && !h.error));
</script>

<SettingRow
  label="What agents may always do"
  description="What you told BeagleTerm to always allow, or to always ask about when it reviews. Each covers exactly one request in one project. BeagleTerm only sees what an agent asks permission for. Agents do some things without asking, like reading project files."
  stacked
>
  {#snippet control()}
    <div class="review-rules" data-testid="review-rules">
      {#if none}<p class="empty">Nothing remembered yet.</p>{/if}
      {#each hosts as host (host.via ?? '')}
        {#if host.rules.length || host.error}
          {#if hosts.length > 1}<h4>{hostLabelOf(host.key, host.hostLabel)}</h4>{/if}
          {#if host.error}<p class="error" role="alert">{host.error}</p>{/if}
          {#each host.rules as rule (rule.id)}
            <div class="rule" data-testid="review-rule" data-answer={rule.answer}>
              <span class="answer">{rule.answer === 'allow' ? 'Always allow' : 'Always ask'}</span>
              <span class="what"><code>{rule.subject}</code><small>{rule.project}</small></span>
              <button type="button" class="sk-btn" disabled={removing !== null} aria-label="Remove: {rule.subject}"
                onclick={() => void remove(host, rule)}>Remove</button>
            </div>
          {/each}
        {/if}
      {/each}
    </div>
  {/snippet}
</SettingRow>

<style>
  .review-rules { display: flex; flex-direction: column; gap: 6px; width: 100%; }
  .review-rules h4 { margin: 6px 0 0; font-size: 0.86em; }
  .empty, .rule small { color: var(--fg-secondary); margin: 0; }
  .error { color: var(--intent-error); margin: 0; }
  .rule { display: grid; grid-template-columns: 7.5em minmax(0, 1fr) auto; gap: 10px; align-items: center; }
  .answer { font-weight: 600; font-size: 0.86em; }
  .what { display: flex; flex-direction: column; min-width: 0; }
  .what code { overflow-wrap: anywhere; }
</style>
