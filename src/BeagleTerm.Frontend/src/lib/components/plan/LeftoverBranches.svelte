<script lang="ts">
  /** The branches of a project whose work is not merged, and what the user can do about each: have it merged, or drop it for a reason. */
  import { count } from '$lib/utils/formats.svelte';
  import { hostInText, hostLabelOf } from '$lib/utils/host-name';
  import { ageText } from '$lib/utils/project-plan';
  import { capitalized, plural } from '$lib/utils/plan-words';
  import { isEnded } from '$lib/utils/backlog';
  import { backlogStore } from '$lib/stores/backlog.svelte';
  import { branchesStore, type ProjectBranch } from '$lib/stores/branches.svelte';
  import { planAccess } from '$lib/stores/plan-access.svelte';

  interface Props { queues: Array<{ hostKey: string; project: string }>; now: number; manyHosts?: boolean }
  let { queues, now, manyHosts = false }: Props = $props();

  /** Those with something to show. A host that follows no branches says no counts, and is not asked. */
  const places = $derived(queues.flatMap((q) => {
    const c = backlogStore.host(q.hostKey)?.branches?.find((b) => b.project === q.project);
    return c && c.notOnMain > 0 ? [{ ...q, notOnMain: c.notOnMain, leftovers: c.leftovers }] : [];
  }));
  const asked = $derived(places.map((p) => `${p.hostKey}\n${p.project}\n${p.notOnMain}\n${p.leftovers}`).join('\n\n'));
  // Read again when a host counts anew, and not for every other word of its state.
  $effect(() => {
    if (!asked) return;
    for (const line of asked.split('\n\n')) {
      const [hostKey, project] = line.split('\n');
      void branchesStore.load(hostKey, project);
    }
  });
  const total = $derived(places.reduce((n, p) => n + p.notOnMain, 0));
  /** Main is not where all of them belong. */
  const elsewhere = $derived(places.some((p) => branchesStore.of(p.hostKey, p.project)?.branches.some((b) => b.target)));
  const left = $derived(places.reduce((n, p) => n + p.leftovers, 0));

  let busy = $state<string | null>(null);
  let error = $state<string | null>(null);
  let dropping = $state<{ key: string; reason: string } | null>(null);
  const keyOf = (p: { hostKey: string; project: string }, b: ProjectBranch) => `${p.hostKey} ${p.project} ${b.name}`;

  /** One item settles them all, and waits or is at work. */
  const beingSettled = (p: { hostKey: string; project: string }) =>
    Object.values(backlogStore.host(p.hostKey)?.items ?? {}).some((i) => i.settlesBranches && i.project === p.project && !isEnded(i));

  const STANDING: Record<ProjectBranch['standing'], string> = {
    leftover: 'Left over', proposed: 'Pull request open', 'at-work': 'Being worked on', untold: 'Could not be read'
  };
  function holds(b: ProjectBranch): string {
    const parts = [
      b.commits ? plural(b.commits, 'commit', 'commits') : null,
      b.uncommitted ? `${plural(b.uncommitted, 'file', 'files')} not committed` : null,
      b.target ? `not on ${b.target}` : null,
      b.request ? `#${b.request.number} ${b.request.state}` : b.requestTold ? null : 'its pull request could not be read',
      b.changedAt ? `changed ${ageText(b.changedAt, now)}` : null,
      b.by ? `by ${b.by}` : null
    ];
    return parts.filter(Boolean).join(', ');
  }

  async function run(key: string, act: () => Promise<string | null>) {
    if (busy) return;
    busy = key;
    error = await act();
    busy = null;
    if (!error) dropping = null;
  }
  function focusOn(el: HTMLElement) { el.focus(); }
</script>

{#if places.length > 0}
  <section class="branches" tabindex="-1" aria-labelledby="project-branches" data-testid="project-branches" data-plan-section="project-branches">
    <div class="sec"><h3 id="project-branches">{elsewhere ? 'Not merged' : 'Not on main'}</h3><span>{plural(total, 'branch', 'branches')}{left > 0 ? `, ${count(left)} left over` : ''}</span></div>
    {#if left > 0}<p class="why" data-testid="branches-hold">Nobody has touched {left === total ? (left === 1 ? 'it' : 'them') : left === 1 ? 'one of them' : `${count(left)} of them`} for a while. Nothing new starts in this project until {left === 1 ? 'it is' : 'they are'} merged or dropped.</p>{/if}
    {#each places as p (`${p.hostKey} ${p.project}`)}
      {@const list = branchesStore.of(p.hostKey, p.project)}
      {@const failed = branchesStore.error(p.hostKey, p.project)}
      {#if manyHosts}<h4>{capitalized(`on ${hostInText(hostLabelOf(p.hostKey))}`)}</h4>{/if}
      {#if failed}<p class="why" role="status">They could not be read: {failed}</p>{:else if !list}<p class="why" role="status">Reading the branches</p>{/if}
      {#if p.leftovers > 0 && beingSettled(p)}
        <p class="why" data-testid="branches-being-settled">One item in the backlog settles all that is left over.</p>
      {:else if p.leftovers > 0 && planAccess.mayManage}
        <p class="all"><button type="button" class="plan-btn" disabled={busy !== null} onclick={() => run(`${p.hostKey} ${p.project}`, () => branchesStore.settleAll(p.hostKey, p.project))}>Settle them all</button>
          <small>One agent merges or drops each branch that is left over.</small></p>
      {/if}
      {#if list?.problem}<p class="why">Not everything could be read: {list.problem}</p>{/if}
      <ul>
        {#each list?.branches ?? [] as b (b.name)}
          {@const key = keyOf(p, b)}
          <li data-testid="branch" data-standing={b.standing}>
            <span><b>{b.name}</b><small><span data-tone={b.standing === 'leftover' ? 'need' : 'quiet'}>{STANDING[b.standing]}</span>. {holds(b)}</small></span>
            {#if planAccess.mayManage && b.standing !== 'at-work' && b.standing !== 'untold' && dropping?.key !== key}
              <button type="button" class="plan-btn" aria-label={`Merge ${b.name}`} disabled={busy !== null} onclick={() => run(key, () => branchesStore.merge(p.hostKey, p.project, b))}>Merge it</button>
              <button type="button" class="plan-btn" aria-label={`Drop ${b.name}`} disabled={busy !== null} onclick={() => { error = null; dropping = { key, reason: '' }; }}>Drop it</button>
            {/if}
            {#if dropping?.key === key}
              <form onsubmit={(e) => { e.preventDefault(); const reason = dropping!.reason.trim(); if (reason) void run(key, () => branchesStore.drop(p.hostKey, p.project, b, reason)); }}>
                <label><span>Why is it not wanted?</span><input type="text" maxlength="500" bind:value={dropping.reason} use:focusOn /></label>
                <small>A copy of its commits and changed files is kept for 90 days, without what git ignores. Its folder and the branch go now, here and on the remote.</small>
                <div><button type="submit" class="plan-btn primary" disabled={busy !== null || !dropping.reason.trim()}>{busy === key ? 'Dropping' : 'Drop it'}</button>
                  <button type="button" class="plan-btn" disabled={busy !== null} onclick={() => { dropping = null; }}>Cancel</button></div>
              </form>
            {/if}
          </li>
        {/each}
      </ul>
    {/each}
    {#if error}<p role="alert" data-tone="trouble">{error}</p>{/if}
  </section>
{/if}

<style>
  .branches { max-width: 62em; margin-top: 24px; }
  .sec { display: flex; flex-wrap: wrap; align-items: baseline; gap: 0 10px; margin-bottom: 6px; }
  .sec span { font-size: 0.86em; color: var(--text-muted); }
  h3 { margin: 0; font-size: 1em; font-weight: 650; }
  h4 { margin: 8px 0 2px; font-size: 0.94em; font-weight: 650; }
  p { margin: 6px 0 0; overflow-wrap: anywhere; }
  .why { margin: 0 0 8px; max-width: 78ch; font-size: 0.9em; color: var(--text-muted); }
  .all { display: flex; flex-wrap: wrap; align-items: center; gap: 6px 10px; margin: 0 0 8px; }
  ul { margin: 0; padding: 0; list-style: none; }
  li { display: flex; flex-wrap: wrap; align-items: center; gap: 6px 10px; padding: 6px 0; border-top: 1px solid var(--border); }
  li > span { flex: 1 1 18em; min-width: 0; overflow-wrap: anywhere; }
  small { display: block; font-size: 0.88em; color: var(--text-muted); }
  form { display: grid; flex: 1 1 100%; gap: 8px; max-width: 34em; padding: 10px 12px; border: 1px solid var(--border-strong); border-radius: 8px; }
  label { display: grid; gap: 3px; }
  label > span { font-size: 0.88em; color: var(--text-muted); }
  input { min-height: 32px; padding: 5px 9px; border: 1px solid var(--border-strong); border-radius: 6px; background: var(--surface-base); color: inherit; font: inherit; }
</style>
