<script lang="ts">
  /** The trackers a project's work is imported from: what the last read found, stop one, or add one. The daemon says which kinds there are. */
  import { hostInText, hostLabelOf } from '$lib/utils/host-name';
  import { type BacklogSourceInfo, type BacklogSourceKind, type BacklogSourceStart, type BacklogTagRule } from '$lib/utils/backlog';
  import { ageText } from '$lib/utils/project-plan';
  import { capitalized, plural } from '$lib/utils/plan-words';
  import { runsWith } from '$lib/utils/work-list';
  import { backlogStore } from '$lib/stores/backlog.svelte';
  import { planAccess } from '$lib/stores/plan-access.svelte';
  import StartsOn from './StartsOn.svelte';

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
  let form = $state<{
    hostKey: string; kinds: BacklogSourceKind[]; kind: string; settings: Record<string, string>; start: BacklogSourceStart;
    /** The source whose agents are changed; its tracker and settings stay. */
    changes?: { id: string; name: string };
  } | null>(null);
  let busy = $state(false);
  let error = $state<string | null>(null);
  const place = $derived(addable.find((p) => p.hostKey === form?.hostKey));
  const takes = $derived((form && backlogStore.host(form.hostKey)?.agents) ?? []);
  const givesAgy = (s: BacklogSourceStart) => [s, ...s.rules].some((r) => r.agent === 'agy');
  const startsAgy = $derived(!!form && givesAgy(form.start));
  const wanted = $derived(form?.changes ? [] : form?.kinds.find((k) => k.kind === form?.kind)?.settings ?? []);

  function open() {
    error = null;
    const [{ hostKey, kinds }] = addable;
    form = { hostKey, kinds, kind: kinds[0].kind, settings: {}, start: { agent: 'claude', model: null, effort: null, rules: [], skipPermissions: true } };
  }
  function edit(s: BacklogSourceInfo & { hostKey: string }) {
    error = null;
    const { agent, model, effort, skipPermissions } = s;
    form = { hostKey: s.hostKey, kinds: [], kind: s.kind, settings: {}, changes: { id: s.id, name: nameOf(s) }, start: { agent, model, effort, skipPermissions, rules: s.rules.map((r) => ({ ...r })) } };
  }
  function setRule(at: number, to: Partial<BacklogTagRule>) {
    if (form) form.start.rules = form.start.rules.map((r, i) => (i === at ? { ...r, ...to } : r));
  }
  const addRule = () => form?.start.rules.push({ tag: '', agent: 'agy', model: null, effort: null });
  function choose(hostKey: string, kind?: string) {
    if (!form) return;
    const kinds = addable.find((p) => p.hostKey === hostKey)?.kinds ?? form.kinds;
    form = { ...form, hostKey, kinds, kind: kind ?? kinds[0].kind, settings: {}, start: withoutModels(form.start) };
  }
  /** Another host may know other models. */
  const withoutModels = (s: BacklogSourceStart): BacklogSourceStart => ({ ...s, model: null, effort: null, rules: s.rules.map((r) => ({ ...r, model: null, effort: null })) });
  async function submit(e: SubmitEvent) {
    e.preventDefault();
    if (!form || busy) return;
    if (form.changes ? !backlogStore.host(form.hostKey) : !place) {
      error = `The backlog on ${hostInText(hostLabelOf(form.hostKey))} cannot be reached now. What you filled in stays here.`;
      return;
    }
    const settings = Object.fromEntries(Object.entries(form.settings).map(([k, v]) => [k, v.trim()]).filter(([, v]) => v !== ''));
    const missing = wanted.find((s) => s.required && !settings[s.name]);
    const start = { ...$state.snapshot(form.start), rules: form.start.rules.map((r) => ({ ...r, tag: r.tag.trim() })) };
    error = missing ? `Fill in ${missing.name}.` : start.rules.some((r) => !r.tag) ? 'Fill in the tag of each rule, or remove it.' : null;
    if (error) return;
    busy = true;
    error = form.changes ? await backlogStore.updateSource(form.hostKey, form.changes.id, start)
      // A host that takes no models has no rules either, and no word on permissions.
      : await backlogStore.addSource({ hostKey: form.hostKey, project: place!.project, kind: form.kind, settings, start: takes.length > 0 ? start : { agent: start.agent } });
    busy = false;
    if (!error) form = null;
  }
  async function stop(s: BacklogSourceInfo & { hostKey: string }) {
    if (!confirm(`Stop importing from ${s.kind} into ${name ?? s.projectName}? What waits from it leaves the backlog; the tasks stay in ${s.kind}.`)) return;
    error = await backlogStore.removeSource(s.hostKey, s.id);
  }
  const nameOf = (s: BacklogSourceInfo) => [capitalized(s.kind), ...Object.entries(s.settings).filter(([k]) => k !== 'web').map(([k, v]) => `${k} ${v}`)].join(', ');
  function read(source: BacklogSourceInfo): string {
    const { status: s } = source;
    const waiting = plural(s.queued, 'waits', 'wait');
    return `${s.lastPullAt ? `Read ${ageText(Date.parse(s.lastPullAt), now)}, ${waiting} from it${s.skipped ? `, ${s.skipped} skipped` : ''}` : 'Not read yet'}. New ones run with ${runsWith(source)}`;
  }
  const rulesOf = (s: BacklogSourceInfo) => [...s.rules.map((r) => `Tagged ${r.tag}: ${runsWith(r)}`), ...(givesAgy(s) ? [s.skipPermissions ? 'Antigravity asks only before risky commands, in a worktree of its own' : 'Antigravity asks for permission each time'] : [])].join('. ');
</script>

{#if sources.length > 0 || form || (addable.length > 0 && planAccess.mayManage)}
  <div class="sources" data-testid="work-sources">
    {#if sources.length > 0}
      <h4>{unlisted ? 'Imported for a project its host no longer lists' : 'Imported from'}</h4>
      <ul>
        {#each sources as s (`${s.hostKey} ${s.id}`)}
          <li data-testid="work-source" data-kind={s.kind}>
            <span>{#if unlisted}<b>{s.projectName}</b>{' '}{/if}{nameOf(s)}{unlisted ? `, on ${hostInText(hostLabelOf(s.hostKey))}` : ''}<small data-tone={s.status.lastError ? 'trouble' : 'quiet'}>{s.status.lastError ?? read(s)}</small>{#if rulesOf(s)}<small data-testid="work-source-rules">{rulesOf(s)}</small>{/if}</span>
            {#if planAccess.mayManage && backlogStore.host(s.hostKey)?.agents}<button type="button" class="plan-btn" data-testid="work-source-change" aria-label={`Change the agents of ${nameOf(s)}`} onclick={() => edit(s)}>Agents</button>{/if}
            {#if planAccess.mayManage}<button type="button" class="plan-btn" aria-label={`Stop importing from ${nameOf(s)}`} onclick={() => stop(s)}>Stop importing</button>{/if}
          </li>
        {/each}
      </ul>
    {/if}
    {#if form}
      <form onsubmit={submit} data-testid="work-source-form">
        {#if form.changes}<p>Agents for what {form.changes.name} imports from now on. What waits already keeps its own.</p>
        {:else}
        {#if addable.length > 1 || !place}
          <label><span>On</span><select class="plan-btn" value={form.hostKey} onchange={(e) => choose(e.currentTarget.value)}>{#if !place}<option value={form.hostKey}>{hostLabelOf(form.hostKey)}</option>{/if}{#each addable as p (p.hostKey)}<option value={p.hostKey}>{hostLabelOf(p.hostKey)}</option>{/each}</select></label>
        {/if}
        <label><span>Tracker</span><select class="plan-btn" value={form.kind} onchange={(e) => choose(form!.hostKey, e.currentTarget.value)}>{#each form.kinds as k (k.kind)}<option value={k.kind}>{capitalized(k.kind)}</option>{/each}</select></label>
        {/if}
        {#each wanted as s (s.name)}
          <label><span>{capitalized(s.name)}{s.required ? '' : ', if you like'}</span>
            <input type="text" value={form.settings[s.name] ?? ''} title={s.help} oninput={(e) => { if (form) form.settings[s.name] = e.currentTarget.value; }} /><small>{s.help}</small></label>
        {/each}
        <StartsOn value={form.start} {takes} label="Agent for what it imports" testId="source" onchange={(v) => { if (form) form.start = { ...form.start, ...v }; }} />
        {#if takes.length > 0}
          {#each form.start.rules as r, i (i)}
            <fieldset data-testid="source-rule">
              <legend>{i === 0 ? 'Unless it has the tag' : 'Or the tag'}</legend>
              <label><span>Tag</span><input type="text" maxlength="64" value={r.tag} oninput={(e) => setRule(i, { tag: e.currentTarget.value })} /></label>
              <StartsOn value={r} {takes} testId="rule" onchange={(v) => setRule(i, v)} />
              <button type="button" class="plan-link" onclick={() => { if (form) form.start.rules = form.start.rules.filter((_, n) => n !== i); }}>Remove this rule</button>
            </fieldset>
          {/each}
          {#if form.start.rules.length > 1}<small>The first rule whose tag a task has counts.</small>{/if}
          <div><button type="button" class="plan-link" data-testid="source-rule-add" onclick={addRule}>Other agent for a tag</button></div>
          {#if startsAgy}
            <label class="check"><input type="checkbox" checked={form.start.skipPermissions} data-testid="source-skip" onchange={(e) => { if (form) form.start.skipPermissions = e.currentTarget.checked; }} /><span>Let Antigravity ask only before risky commands</span>
              <small>It then runs commands and scripts as you and edits its worktree unasked. It asks before administrator rights, pushes that rewrite history, publishing, recursive deletes outside the worktree and showing secrets. What a script does is not checked. On Windows Antigravity’s own Auto mode decides what it asks. Only in a worktree of its own; where none can be made, it asks each time.</small></label>
          {/if}
        {/if}
        <div><button type="submit" class="plan-btn primary" disabled={busy}>{form.changes ? (busy ? 'Saving' : 'Save') : busy ? 'Adding' : 'Import'}</button> <button type="button" class="plan-btn" onclick={() => { form = null; error = null; }}>Cancel</button></div>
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
  fieldset { display: grid; gap: 8px; margin: 0; padding: 8px 10px 10px; border: 1px solid var(--border); border-radius: 6px; }
  legend { padding: 0 4px; font-size: 0.88em; color: var(--text-muted); }
  .check { grid-template-columns: auto 1fr; align-items: center; gap: 3px 8px; }
  .check input { min-height: 0; }
  .check > span { font-size: 1em; color: inherit; }
  .check small { grid-column: 2; }
  form p { margin: 0; }
  select { background: var(--surface-base); }
  p { margin: 6px 0 0; overflow-wrap: anywhere; }
</style>
