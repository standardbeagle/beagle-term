<script lang="ts">
  /**
   * Choose a project on a host: type to filter, last used first. It holds no store and sends nothing; the caller gives
   * hosts, projects and the choice, and hears each new choice through `onselect`. `project` is empty in a choice when the
   * chosen host does not have the project that was chosen before: the picker says so, and the caller waits for another.
   * A host with the key `ANY_HOST` stands for none chosen: then the projects of all hosts are listed, each once.
   *
   * Two shapes. `button` opens the list under its button, in the flow of the page, so no scrolling parent cuts it off.
   * `inline` is the list alone and fills its parent (the phone puts it in a sheet).
   *
   * Keys: arrows, Home/End (with nothing typed) and Enter in the list; Esc closes it, and in the inline shape clears what is
   * typed. An Esc it has no use for is left to the parent.
   */
  import { ANY_HOST } from '$lib/utils/backlog';
  import { tick } from 'svelte';
  import { on } from 'svelte/events';
  import {
    MAX_PICKER_ROWS, choiceOnHost, onAnyHost, pickerRows,
    type PickerChoice, type PickerHost, type PickerProject, type PickerRow
  } from '$lib/utils/project-picker';

  interface Props {
    hosts: readonly PickerHost[];
    projects: readonly PickerProject[];
    selected: PickerChoice;
    onselect: (choice: PickerChoice) => void;
    shape?: 'button' | 'inline';
    /** Whether the host can be chosen here; by default when there is more than one. */
    showHost?: boolean;
  }

  let { hosts, projects: given, selected, onselect, shape = 'button', showHost }: Props = $props();
  const projectsFor = (hostKey: string) => (hostKey === ANY_HOST ? onAnyHost(given) : given);
  const projects = $derived(projectsFor(selected.hostKey));
  const where = $derived(selected.hostKey === ANY_HOST ? '' : ' on this host');

  const uid = $props.id();
  let open = $state(false);
  let query = $state('');
  let at = $state(0);
  /** The name of the project that the newly chosen host does not have. */
  let missing = $state<string | null>(null);
  let buttonEl: HTMLButtonElement | undefined = $state();
  let inputEl: HTMLInputElement | undefined = $state();
  let listEl: HTMLElement | undefined = $state();

  const hostShown = $derived(showHost ?? hosts.length > 1);
  const host = $derived(hosts.find((h) => h.key === selected.hostKey));
  const chosen = $derived(projects.find((p) => p.hostKey === selected.hostKey && p.project === selected.project));
  const listed = $derived(shape === 'inline' || open);
  const found = $derived<PickerRow[]>(listed ? pickerRows(projects, hosts, selected.hostKey, query) : []);
  const rows = $derived(found.slice(0, MAX_PICKER_ROWS));
  const active = $derived(Math.min(at, rows.length - 1));
  /** How many of the host's projects are left out until something is typed. */
  const leftOut = $derived(listed && !query.trim() ? projects.filter((p) => p.hostKey === selected.hostKey && !p.offered).length : 0);

  const isChosen = (r: PickerRow) => r.item.hostKey === selected.hostKey && r.item.project === selected.project;

  async function show(): Promise<void> {
    open = true;
    query = '';
    at = 0;
    await tick();
    at = Math.max(0, rows.findIndex(isChosen));
    inputEl?.focus();
    reveal();
  }

  function hide(): void {
    open = false;
    query = '';
    buttonEl?.focus();
  }

  function reveal(): void {
    void tick().then(() => listEl?.querySelector('[data-active="true"]')?.scrollIntoView?.({ block: 'nearest' }));
  }

  function pick(r: PickerRow | undefined): void {
    if (!r) return;
    missing = null;
    onselect({ hostKey: r.item.hostKey, project: r.item.project });
    if (shape === 'button') hide();
  }

  function chooseHost(key: string): void {
    const next = choiceOnHost(projectsFor(key), key, selected.project);
    missing = selected.project && !next.project ? (chosen?.name ?? null) : null;
    at = 0;
    onselect(next);
  }

  function go(to: number): void {
    at = Math.max(0, Math.min(to, rows.length - 1));
    reveal();
  }

  function onkeydown(e: KeyboardEvent): void {
    if (e.isComposing) return;
    if (e.key === 'ArrowDown') go(active + 1);
    else if (e.key === 'ArrowUp') go(active - 1);
    else if (e.key === 'Home' && !query) go(0);
    else if (e.key === 'End' && !query) go(rows.length - 1);
    else if (e.key === 'Enter') pick(rows[active]);
    else if (e.key === 'Escape' && shape === 'button') hide();
    else if (e.key === 'Escape' && query) query = '';
    else return;
    e.preventDefault();
    e.stopPropagation();
  }

  // On the field itself: Svelte hears an `onkeydown` attribute at the root of the page, after every listener in between.
  $effect(() => (inputEl ? on(inputEl, 'keydown', onkeydown) : undefined));
</script>

<div class="picker" class:inline={shape === 'inline'} data-testid="project-picker">
  {#if hostShown}
    <label class="host">
      <span>Host</span>
      <select data-testid="project-picker-host" value={selected.hostKey}
        onchange={(e) => chooseHost((e.currentTarget as HTMLSelectElement).value)}>
        {#each hosts as h (h.key)}<option value={h.key}>{h.label}{h.reachable ? '' : ' (away)'}</option>{/each}
      </select>
    </label>
  {/if}

  {#if shape === 'button'}
    <span class="caption" id={`${uid}-caption`}>Project</span>
    <button type="button" class="chosen" bind:this={buttonEl} data-testid="project-picker-button"
      aria-haspopup="listbox" aria-expanded={open} aria-labelledby={`${uid}-caption ${uid}-value`}
      title={chosen?.path ?? undefined}
      onclick={() => (open ? hide() : void show())}
      onkeydown={(e) => {
        if (open || (e.key !== 'ArrowDown' && e.key !== 'ArrowUp')) return;
        e.preventDefault();
        e.stopPropagation();
        void show();
      }}>
      <span class="name" class:none={!chosen} id={`${uid}-value`}>{chosen?.name ?? 'Choose a project'}</span>
      <span class="arrow" aria-hidden="true">▾</span>
    </button>
  {/if}

  {#if host && !host.reachable}
    <p class="note" role="status" data-testid="project-picker-away">{host.label} is away. Its projects are here again once it is connected.</p>
  {:else if missing && !chosen}
    <p class="note" role="status" data-testid="project-picker-missing">{missing} isn't on {host?.label ?? 'this host'}. Choose another project.</p>
  {/if}

  {#if listed}
    <div class="panel">
      <input type="text" class="filter" bind:this={inputEl} bind:value={query} data-testid="project-picker-filter"
        role="combobox" aria-label="Find a project" aria-autocomplete="list" aria-expanded="true" aria-controls={`${uid}-list`}
        aria-activedescendant={rows.length ? `${uid}-o${active}` : undefined}
        placeholder="Type to find a project" autocomplete="off" spellcheck="false" maxlength="200"
        oninput={() => (at = 0)} />
      <div class="list" role="listbox" id={`${uid}-list`} aria-label="Projects" bind:this={listEl} data-testid="project-picker-list">
        {#each rows as r, i (`${r.item.hostKey}\n${r.item.project}`)}
          <!-- svelte-ignore a11y_click_events_have_key_events (the filter field has the keys) -->
          <div class="row" role="option" tabindex="-1" id={`${uid}-o${i}`} aria-selected={isChosen(r)} data-active={i === active}
            data-testid="project-picker-option" data-project={r.item.project} title={r.item.path ?? undefined}
            onmousedown={(e) => e.preventDefault()} onclick={() => pick(r)}>
            <span class="name">{r.item.name}</span>
            {#if r.elsewhere}<span class="where">on {r.elsewhere}</span>{/if}
            {#if r.showPath}<span class="path">{r.item.path}</span>{/if}
          </div>
        {/each}
      </div>
      {#if rows.length === 0}
        <p class="note" role="status" data-testid="project-picker-empty">
          {query.trim()
            ? `No project matches "${query.trim()}". One you open a terminal in is listed here.`
            : leftOut ? `No projects to offer${where}.` : `No projects${where} yet. Open a terminal in one first.`}
        </p>
      {:else if found.length > rows.length}
        <p class="note">{found.length - rows.length} more. Type to narrow the list.</p>
      {/if}
      {#if leftOut}
        <p class="note" data-testid="project-picker-left-out">Hidden: {leftOut} temporary, missing or agent {leftOut === 1 ? 'folder' : 'folders'}. Type a name to find one.</p>
      {/if}
    </div>
  {/if}
</div>

<style>
  .picker {
    display: flex;
    flex-direction: column;
    gap: 2px;
    min-width: 0;
    color: var(--text-muted);
  }

  .picker.inline {
    height: 100%;
    min-height: 0;
  }

  .host {
    display: flex;
    flex-direction: column;
    gap: 2px;
    margin-bottom: 4px;
  }

  .host select,
  .filter,
  .chosen {
    min-width: 0;
    padding: 3px 6px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--bg-primary);
    color: var(--text-primary);
    font: inherit;
  }

  .chosen {
    display: flex;
    align-items: center;
    gap: 6px;
    text-align: left;
    cursor: pointer;
  }

  .chosen .name {
    flex: 1;
  }

  .name.none {
    color: var(--text-muted);
  }

  .panel {
    display: flex;
    flex-direction: column;
    gap: 4px;
    min-height: 0;
    margin-top: 2px;
  }

  .inline .panel {
    flex: 1;
  }

  .list {
    max-height: 16em;
    overflow-y: auto;
    overscroll-behavior: contain;
  }

  .inline .list {
    flex: 1;
    max-height: none;
    min-height: 0;
  }

  .row {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    align-content: center;
    column-gap: 8px;
    padding: 3px 6px;
    border-radius: 4px;
    color: var(--text-primary);
    cursor: pointer;
  }

  .row:hover {
    background: var(--surface-hover);
  }

  .row[data-active='true'] {
    background: var(--surface-hover);
    outline: 1px solid var(--focus-ring);
    outline-offset: -1px;
  }

  .row[aria-selected='true'] .name {
    font-weight: 600;
  }

  .name {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .where {
    color: var(--text-muted);
  }

  .path {
    flex-basis: 100%;
    color: var(--text-muted);
    overflow-wrap: anywhere;
  }

  .note {
    margin: 0;
    color: var(--text-muted);
  }

  .chosen:focus-visible,
  .filter:focus-visible,
  .host select:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }

  @media (pointer: coarse) {
    .host select,
    .filter,
    .chosen,
    .row {
      min-height: 44px;
    }
  }
</style>
