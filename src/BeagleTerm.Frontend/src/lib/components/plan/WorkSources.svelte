<script lang="ts">
  /** The trackers a project's work is imported from: what the last read found, stop one, or add one. The daemon says which kinds there are. */
  import { hostInText, hostLabelOf } from '$lib/utils/host-name';
  import { BACKLOG_AGENTS, type BacklogAgent, type BacklogSourceInfo, type BacklogSourceKind } from '$lib/utils/backlog';
  import { ageText } from '$lib/utils/project-plan';
  import { capitalized, plural } from '$lib/utils/plan-words';
  import { agentName } from '$lib/utils/work-list';
  import { backlogStore } from '$lib/stores/backlog.svelte';
  import { planAccess } from '$lib/stores/plan-access.svelte';

  interface Props {
    queues: Array<{ hostKey: string; project: string }>;
    name?: string;
    now: number;
    /** Its host lists none of these projects any more: each source says its own, and none can be added. */
    unlisted?: boolean;
  }
  let { queues, name, now, unlisted = false }: Props = $props();

  const places = $derived(queues.flatMap((q) => {
    const host = backlogStore.host(q.hostKey);
    return host && (host.sourceKinds.length > 0 || host.sources.length > 0) ? [{ ...q, kinds: host.sourceKinds, sources: host.sources.filter((s) => s.project === q.project) }] : [];
  }));
  const sources = $derived(places.flatMap((p) => p.sources.map((s) => ({ ...s, hostKey: p.hostKey }))));
  const addable = $derived(unlisted ? [] : places.filter((p) => p.kinds.length > 0));

  /** `kinds` as they were when the host was chosen: it can go away while this is filled in. */
  let form = $state<{ hostKey: string; kinds: BacklogSourceKind[]; kind: string; settings: Record<string, string>; agent: BacklogAgent } | null>(null);
  let busy = $state(false);
  let error = $state<string | null>(null);
  const place = $derived(addable.find((p) => p.hostKey === form?.hostKey));
  const wanted = $derived(form?.kinds.find((k) => k.kind === form?.kind)?.settings ?? []);

  function open() {
    error = null;
    const [{ hostKey, kinds }] = addable;
    form = { hostKey, kinds, kind: kinds[0].kind, settings: {}, agent: 'claude' };
  }
  function choose(hostKey: string, kind?: string) {
    if (!form) return;
    const kinds = addable.find((p) => p.hostKey === hostKey)?.kinds ?? form.kinds;
    form = { ...form, hostKey, kinds, kind: kind ?? kinds[0].kind, settings: {} };
  }
  async function submit(e: SubmitEvent) {
    e.preventDefault();
    if (!form || busy) return;
    if (!place) {
      error = `The backlog on ${hostInText(hostLabelOf(form.hostKey))} cannot be reached now. What you filled in stays here.`;
      return;
    }
    const settings = Object.fromEntries(Object.entries(form.settings).map(([k, v]) => [k, v.trim()]).filter(([, v]) => v !== ''));
    const missing = wanted.find((s) => s.required && !settings[s.name]);
    error = missing ? `Fill in ${missing.name}.` : null;
    if (missing) return;
    busy = true;
    error = await backlogStore.addSource({ hostKey: form.hostKey, project: place.project, kind: form.kind, settings, agent: form.agent });
    busy = false;
    if (!error) form = null;
  }
  async function stop(s: BacklogSourceInfo & { hostKey: string }) {
    if (!confirm(`Stop importing from ${s.kind} into ${name ?? s.projectName}? What waits from it leaves the backlog; the tasks stay in ${s.kind}.`)) return;
    error = await backlogStore.removeSource(s.hostKey, s.id);
  }
  const nameOf = (s: BacklogSourceInfo) => [capitalized(s.kind), ...Object.entries(s.settings).filter(([k]) => k !== 'web').map(([k, v]) => `${k} ${v}`)].join(', ');
  function read({ status: s, agent }: BacklogSourceInfo): string {
    const waiting = plural(s.queued, 'waits', 'wait');
    return `${s.lastPullAt ? `Read ${ageText(Date.parse(s.lastPullAt), now)}, ${waiting} from it${s.skipped ? `, ${s.skipped} skipped` : ''}` : 'Not read yet'}. New ones run with ${agentName(agent)}`;
  }
</script>

{#if sources.length > 0 || form || (addable.length > 0 && planAccess.mayManage)}
  <div class="sources" data-testid="work-sources">
    {#if sources.length > 0}
      <h4>{unlisted ? 'Imported for a project its host no longer lists' : 'Imported from'}</h4>
      <ul>
        {#each sources as s (`${s.hostKey} ${s.id}`)}
          <li data-testid="work-source" data-kind={s.kind}>
            <span>{#if unlisted}<b>{s.projectName}</b>{' '}{/if}{nameOf(s)}{unlisted ? `, on ${hostInText(hostLabelOf(s.hostKey))}` : ''}<small data-tone={s.status.lastError ? 'trouble' : 'quiet'}>{s.status.lastError ?? read(s)}</small></span>
            {#if planAccess.mayManage}<button type="button" class="plan-btn" aria-label={`Stop importing from ${nameOf(s)}`} onclick={() => stop(s)}>Stop importing</button>{/if}
          </li>
        {/each}
      </ul>
    {/if}
    {#if form}
      <form onsubmit={submit} data-testid="work-source-form">
        {#if addable.length > 1 || !place}
          <label><span>On</span><select class="plan-btn" value={form.hostKey} onchange={(e) => choose(e.currentTarget.value)}>{#if !place}<option value={form.hostKey}>{hostLabelOf(form.hostKey)}</option>{/if}{#each addable as p (p.hostKey)}<option value={p.hostKey}>{hostLabelOf(p.hostKey)}</option>{/each}</select></label>
        {/if}
        <label><span>Tracker</span><select class="plan-btn" value={form.kind} onchange={(e) => choose(form!.hostKey, e.currentTarget.value)}>{#each form.kinds as k (k.kind)}<option value={k.kind}>{capitalized(k.kind)}</option>{/each}</select></label>
        {#each wanted as s (s.name)}
          <label><span>{capitalized(s.name)}{s.required ? '' : ', if you like'}</span>
            <input type="text" value={form.settings[s.name] ?? ''} title={s.help} oninput={(e) => { if (form) form.settings[s.name] = e.currentTarget.value; }} /><small>{s.help}</small></label>
        {/each}
        <label><span>Agent for what it imports</span><select class="plan-btn" value={form.agent} onchange={(e) => { if (form) form.agent = e.currentTarget.value as BacklogAgent; }}>{#each BACKLOG_AGENTS as a (a)}<option value={a}>{agentName(a)}</option>{/each}</select></label>
        <div><button type="submit" class="plan-btn primary" disabled={busy}>{busy ? 'Adding' : 'Import'}</button> <button type="button" class="plan-btn" onclick={() => { form = null; error = null; }}>Cancel</button></div>
      </form>
    {:else if addable.length > 0 && planAccess.mayManage}
      <button type="button" class="plan-link" data-testid="work-source-add" onclick={open}>Import from a tracker</button>
    {/if}
    {#if error}<p role="alert" data-tone="trouble">{error}</p>{/if}
  </div>
{/if}

<style>
  .sources { max-width: 62em; margin: 6px 0 18px; font-size: 0.94em; }
  h4 { margin: 0 0 4px; font-size: 1em; font-weight: 650; }
  ul { margin: 0 0 6px; padding: 0; list-style: none; }
  li { display: flex; align-items: center; gap: 12px; padding: 5px 0; border-top: 1px solid var(--border); }
  li > span { flex: 1; min-width: 0; overflow-wrap: anywhere; }
  small { display: block; font-size: 0.88em; color: var(--text-muted); }
  form { display: grid; gap: 10px; max-width: 34em; margin: 6px 0; padding: 12px; border: 1px solid var(--border-strong); border-radius: 8px; }
  label { display: grid; gap: 3px; }
  label > span { font-size: 0.88em; color: var(--text-muted); }
  input { min-height: 32px; padding: 5px 9px; border: 1px solid var(--border-strong); border-radius: 6px; background: var(--surface-base); color: inherit; font: inherit; }
  select { background: var(--surface-base); }
  p { margin: 6px 0 0; overflow-wrap: anywhere; }
</style>
