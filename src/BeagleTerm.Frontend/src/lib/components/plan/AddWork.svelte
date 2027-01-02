<script lang="ts">
  /** The Add work form, over whatever is open. Mounted while `addWork.isOpen`; closing it keeps the text (add-work.svelte.ts). */
  import './plan-parts.css';
  import { onMount, untrack } from 'svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { ANY_HOST, BACKLOG_PRIORITIES, MAX_PROMPT_CHARS, MAX_TITLE_CHARS } from '$lib/utils/backlog';
  import { focusTrap } from '$lib/utils/focus-trap';
  import { capitalized } from '$lib/utils/plan-words';
  import { createFileIntake } from '$lib/utils/file-intake.svelte';
  import { addWork } from '$lib/stores/add-work.svelte';
  import { backlogStore } from '$lib/stores/backlog.svelte';
  import { planAccess } from '$lib/stores/plan-access.svelte';
  import { createHostFit } from '$lib/stores/host-fit.svelte';
  import { pickerProjectsOf } from '$lib/stores/picker-projects';
  import QuestionFiles from '../posts/QuestionFiles.svelte';
  import ProjectPicker from '../ProjectPicker.svelte';
  import StartsOn from './StartsOn.svelte';
  import { PROOF_KINDS, PROOF_NAME, WISH_NAME } from '$lib/utils/proof';
  import type { ProofWish } from '$lib/types/proof';

  const uid = $props.id();
  let field: HTMLTextAreaElement;
  let root: HTMLDivElement;
  let withTitle = $state(addWork.title !== '');
  let withProof = $state(PROOF_KINDS.some((k) => addWork.proof[k]));
  const projects = $derived(pickerProjectsOf(backlogStore.hosts));
  /** The hosts with a backlog, and the last one added to when it is away now. */
  const hosts = $derived.by(() => {
    const keys = backlogStore.hosts.map((h) => h.hostKey);
    const chosen = addWork.place.hostKey;
    const named = (chosen === ANY_HOST || keys.includes(chosen) ? keys : [...keys, chosen]).map((key) => ({ key, label: hostLabelOf(key), reachable: keys.includes(key) }));
    return addWork.canBeAnywhere || chosen === ANY_HOST ? [{ key: ANY_HOST, label: 'Unassigned', reachable: true }, ...named] : named;
  });
  const isAnywhere = $derived(addWork.place.hostKey === ANY_HOST);
  const planned = $derived(!!backlogStore.host(addWork.place.hostKey)?.plans);

  const fit = createHostFit();
  /** A host that comes or goes changes the answer, a change in one's backlog does not. */
  const connected = $derived(backlogStore.hosts.map((h) => h.hostKey).join('\n'));
  $effect(() => {
    void connected;
    const q = { project: addWork.place.project, agent: addWork.agent ?? undefined, hostKey: addWork.place.hostKey };
    untrack(() => (q.project && q.hostKey !== ANY_HOST && backlogStore.hosts.length > 1 ? void fit.ask(q) : fit.forget()));
  });
  const chosen = $derived(fit.hosts.find((h) => h.hostKey === addWork.place.hostKey));
  const better = $derived(fit.suggested === addWork.place.hostKey ? undefined : fit.hosts.find((h) => h.hostKey === fit.suggested));

  /** Files that are there already stay to be seen when the host is changed to one that takes none. */
  const files = $derived(planAccess.mayAttach && (addWork.takesFiles || addWork.files.items.length > 0) ? addWork.files : null);
  const intake = createFileIntake({
    takes: () => files !== null,
    attach: (list, folders) => files?.add(list, folders),
    offer: (list) => files?.offer(list)
  });

  onMount(() => {
    field.focus();
    // A terminal that takes the keyboard while this is open would get the next keys as a command.
    const back = (e: FocusEvent) => { if (!root.contains(e.target as Node) && !(e.target as Element).closest?.('[role="dialog"]')) field.focus(); };
    document.addEventListener('focusin', back);
    return () => document.removeEventListener('focusin', back);
  });

  function onkeydown(e: KeyboardEvent) {
    e.stopPropagation();
    if (e.isComposing || e.defaultPrevented) return;
    if (e.key === 'Escape') { e.preventDefault(); addWork.close(); }
    else if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); void addWork.add(); }
  }
</script>

<div class="behind plan-parts">
  <!-- svelte-ignore a11y_no_noninteractive_element_interactions (Esc, Ctrl+Enter, pasted and dropped files for the whole form) -->
  <div class="add" role="dialog" aria-modal="true" aria-labelledby={`${uid}-h`} tabindex="-1" data-testid="add-work" class:dropping={intake.dropping} bind:this={root} use:focusTrap {onkeydown} {...intake.on}>
    <form onsubmit={(e) => { e.preventDefault(); void addWork.add(); }}>
      <header><h2 id={`${uid}-h`}>Add work</h2><button type="button" class="plan-x" aria-label="Close, and keep what is typed" title="Close (Esc)" data-panel-close onclick={() => addWork.close()}>×</button></header>
      <label><span>What should the agent do?</span>
        <textarea rows="6" maxlength={MAX_PROMPT_CHARS} bind:this={field} bind:value={addWork.prompt} data-testid="add-work-prompt"></textarea>
      </label>
      {#if files}<QuestionFiles {files} disabled={addWork.busy} dropping={intake.dropping} to="this work" />{/if}
      {#if withTitle}
        <label><span>Title</span><input type="text" maxlength={MAX_TITLE_CHARS} bind:value={addWork.title} data-testid="add-work-title" /></label>
      {/if}
      <ProjectPicker {hosts} {projects} selected={addWork.place} onselect={(c) => addWork.choose(c)} />
      {#if chosen || better}
        <div class="fit" aria-live="polite" data-testid="add-work-fit">
          {#if chosen}<p>{hostLabelOf(chosen.hostKey)}: {chosen.text}.</p>{/if}
          {#if better}
            <p>{hostLabelOf(better.hostKey)} has more room: {better.text}.
              <button type="button" class="plan-link" data-testid="add-work-use-host" onclick={() => addWork.choose({ hostKey: better.hostKey, project: addWork.place.project })}>Use {hostLabelOf(better.hostKey)}</button></p>
          {/if}
        </div>
      {/if}
      <div class="pair">
        <!-- In a row of its own above what grows, so that it stays where it is. -->
        <label><span>Priority</span>
          <select class="plan-btn" value={addWork.priority} data-testid="add-work-priority" onchange={(e) => addWork.setPriority(e.currentTarget.value)}>{#each BACKLOG_PRIORITIES as p (p)}<option value={p}>{capitalized(p)}</option>{/each}</select>
        </label>
      </div>
      <div class="pair">
        <StartsOn value={addWork.start} takes={addWork.takes} canBeOpen={addWork.canPick} onchange={(v) => addWork.setStart(v)} testId="add-work" />
      </div>
      {#if withProof && addWork.takesProof}
        <fieldset class="pair" data-testid="add-work-proof">
          <legend>Proof it brings when it is finished</legend>
          {#each PROOF_KINDS as kind (kind)}
            <label><span>{PROOF_NAME[kind]}</span>
              <select class="plan-btn" value={addWork.proof[kind] ?? ''} data-testid={`add-work-proof-${kind}`} onchange={(e) => addWork.setProof(kind, (e.currentTarget.value || null) as ProofWish | null)}>
                <option value="">As its project wants</option>
                {#each Object.entries(WISH_NAME) as [wish, name] (wish)}<option value={wish}>{name}</option>{/each}
              </select>
            </label>
          {/each}
        </fieldset>
      {/if}
      {#if addWork.canPlanNow}
        <label class="check"><input type="checkbox" bind:checked={addWork.planNow} data-testid="add-work-plan-now" /><span>Plan immediately and notify</span></label>
      {/if}
      <p class="note" data-testid="add-work-note">{isAnywhere ? 'It waits until a connected host that has the project has room. That host takes it.' : planned ? 'It is listed as Entered. An agent plans it, and it can start once the plan fits the code and everything else that is ready.' : 'It starts when it is first in line and there is a place for another agent.'}</p>
      <div role="status">{#if addWork.told}<p class="told" data-testid="add-work-told">{addWork.told}</p>{/if}</div>
      {#if addWork.error}<p class="error" role="alert" data-testid="add-work-error">{addWork.error}</p>{/if}
      <footer>
        {#if !withTitle}<button type="button" class="plan-link" onclick={() => { withTitle = true; }}>Give it a title</button>{/if}
        {#if !withProof && addWork.takesProof}<button type="button" class="plan-link" data-testid="add-work-choose-proof" onclick={() => { withProof = true; }}>Choose its proof</button>{/if}
        <span></span>
        <button type="button" class="plan-btn" onclick={() => addWork.close()}>Cancel</button>
        <button type="submit" class="plan-btn primary" data-testid="add-work-submit" disabled={addWork.busy}>{addWork.busy ? 'Adding' : 'Add'}</button>
      </footer>
    </form>
  </div>
</div>

<style>
  .behind { position: fixed; inset: 0; z-index: 60; display: grid; align-items: start; justify-items: center; padding: min(10vh, 90px) 12px 12px; background: var(--scrim-overlay); }
  .add {
    width: min(calc(var(--font-size) * 38), 100%); max-height: 100%; overflow: auto; padding: 14px 18px 16px; border: 1px solid var(--border-strong); border-radius: 10px;
    background: var(--surface-overlay); color: var(--text-primary); font-size: var(--font-size); box-shadow: 0 18px 48px var(--scrim-overlay);
  }
  .add:focus { outline: none; }
  .dropping { border-color: var(--accent); }
  form { display: grid; gap: 12px; }
  header { display: flex; align-items: center; justify-content: space-between; }
  h2 { margin: 0; font-size: 1.15em; font-weight: 650; }
  label { display: grid; gap: 3px; min-width: 0; }
  label > span { font-size: 0.86em; color: var(--text-muted); }
  textarea, input, select { width: 100%; min-height: 34px; padding: 6px 9px; border: 1px solid var(--border-strong); border-radius: 6px; background: var(--surface-base); color: inherit; font: inherit; }
  .check { display: flex; align-items: center; gap: 8px; justify-self: start; cursor: pointer; }
  .check > span { font-size: 1em; color: inherit; }
  .check input { width: auto; min-height: 0; margin: 0; }
  textarea { resize: vertical; line-height: 1.4; }
  option { background: var(--surface-overlay); color: var(--text-primary); }
  .pair { display: grid; grid-template-columns: 1fr 1fr; gap: 12px; }
  fieldset { margin: 0; padding: 0; border: 0; min-width: 0; }
  legend { padding: 0 0 4px; font-size: 0.86em; color: var(--text-muted); }
  .note { margin: 0; font-size: 0.86em; line-height: 1.4; color: var(--text-muted); }
  .fit { display: grid; gap: 4px; font-size: 0.86em; line-height: 1.4; color: var(--text-muted); }
  .fit p { margin: 0; }
  [role='status']:empty { margin-top: -12px; }
  .told { margin: 0; overflow-wrap: anywhere; }
  .error { margin: 0; color: var(--plan-trouble); overflow-wrap: anywhere; }
  footer { display: flex; align-items: center; gap: 8px; }
  footer span { flex: 1; }
  :global([data-input-mode='touch']) :is(textarea, input, select) { min-height: 44px; }
  :global([data-input-mode='touch']) .check { min-height: 44px; }
  :global([data-input-mode='touch']) .check input { min-height: 0; }
  :global([data-input-mode='touch']) .add :global(.question-files button) { min-width: 44px; min-height: 44px; }
  @media (max-width: 600px) {
    .behind { padding: 0; }
    .add { height: 100%; border: 0; border-radius: 0; }
  }
</style>
