<script lang="ts">
  /**
   * Every terminal on every host the phone can reach, grouped by host and then project (`terminals-model.ts`): any
   * of them opens to its screen and compose box, whatever its state. A project with nothing running offers "New
   * terminal here" — the host's daemon starts the user's shell in the project's folder (`store.newTerminal`); the
   * web host allows that only with the Full terminal scope, and says so when it refuses.
   *
   * It opens by state (`terminal-sections.ts`): Needs you, Working, Idle, Ended — the one that waits on the user is at
   * the top whatever project it is in. By project is the other view, one tap away; this device remembers which, and
   * which sections it collapsed. The order holds still while a finger is on the list and moves at most every few
   * seconds, or at once when a card changes section.
   */
  import { hostLabelOf } from '$lib/utils/host-name';
  import { LOCAL_HOST } from '../inbox-model';
  import type { MobileInboxStore } from '../mobile-inbox.svelte';
  import type { ProjectGroup } from '../terminals-model';
  import TerminalCard from './TerminalCard.svelte';
  import ConsolePromptCard from './ConsolePromptCard.svelte';
  import RunCommand from './RunCommand.svelte';
  import { untrack } from 'svelte';
  import { listSlide } from '$lib/utils/list-slide.svelte';
  import {
    loadCollapsed,
    loadViewMode,
    nextOrder,
    saveCollapsed,
    saveViewMode,
    SECTION_ORDER,
    sectionsOf,
    type SectionId,
    type SectionOrder,
    type TerminalsViewMode
  } from '../terminal-sections';

  interface Props {
    store: MobileInboxStore;
    /** Opens a project's own screen (its terminals, messages and summary, in a sheet). */
    onproject?: (g: ProjectGroup) => void;
    /** The device has Full terminal, which running a command needs; null while that is not known. */
    canRun?: boolean | null;
    /** Reads that again. */
    onscopes?: () => void;
  }

  let { store, onproject, canRun = null, onscopes }: Props = $props();
  const groups = $derived(store.terminals);
  /** Console commands waiting on a prompt: answered right here, above the terminals they block. */
  const prompts = $derived(store.consolePrompts);
  const multiHost = $derived(groups.length > 1);
  /** Where "Run a command" can run: every project on a computer that is reachable now. */
  const places = $derived(groups.filter((h) => h.reachable).flatMap((h) => h.projects.flatMap((g) => g.key
    ? [{ id: g.id, key: g.key, name: g.name, hostKey: g.hostKey, via: g.via,
        label: multiHost ? `${g.name} · ${h.hostKey === LOCAL_HOST ? 'Your computer' : hostLabelOf(h.hostKey)}` : g.name }]
    : [])));
  // A run outlives this view: back here, its start or its refusal is on screen.
  let runOpen = $state(untrack(() => store.run.busy));
  // A command that was not typed after all comes back into view, and so does one that waits to be opened.
  $effect(() => {
    if (store.run.ready || (store.run.returned && untrack(() => store.run.busy))) runOpen = true;
  });
  let starting = $state<string | null>(null);
  let errors = $state<Record<string, string>>({});

  let mode = $state<TerminalsViewMode>(loadViewMode());
  let collapsed = $state<Record<SectionId, boolean>>(loadCollapsed());
  /** A finger is on the list: the order holds until it lifts. */
  let touching = $state(false);
  /** The order last drawn (not reactive: it is the memory {@link nextOrder} compares against). */
  let drawn: SectionOrder | null = null;
  const cards = $derived(groups.flatMap((h) => h.projects.flatMap((g) => g.cards)));
  const sections = $derived.by(() => {
    drawn = nextOrder(drawn, cards, Date.now(), { hold: touching });
    return sectionsOf(drawn, cards);
  });
  /** One per section: a card that comes to one does not slide the cards of the others. */
  const slides = Object.fromEntries(SECTION_ORDER.map((id) => [
    id,
    listSlide(() => sections.find((s) => s.id === id)?.cards.map((c) => c.processId) ?? [])
  ])) as Record<SectionId, ReturnType<typeof listSlide>>;

  function setMode(next: TerminalsViewMode): void {
    mode = next;
    saveViewMode(next);
  }

  function toggle(id: SectionId): void {
    collapsed = { ...collapsed, [id]: !collapsed[id] };
    saveCollapsed(collapsed);
  }

  async function start(g: ProjectGroup): Promise<void> {
    if (!g.key || starting) return;
    starting = g.id;
    const { [g.id]: _old, ...rest } = errors;
    errors = rest;
    const refused = await store.newTerminal({ key: g.key, name: g.name, hostKey: g.hostKey, via: g.via });
    starting = null;
    if (refused) errors = { ...errors, [g.id]: refused };
  }
</script>

<section class="terminals" data-testid="mobile-terminals" aria-label="Terminals" data-view={mode}>
  {#if prompts.length}
    <div class="prompts" data-testid="mobile-terminal-prompts">
      {#each prompts as p (p.id)}
        <div class="prompt-card">
          <h3>Waiting for input{#if p.hostKey !== LOCAL_HOST}<span class="off">{' '}· {hostLabelOf(p.hostKey)}</span>{/if}</h3>
          <ConsolePromptCard {store} post={p} />
        </div>
      {/each}
    </div>
  {/if}
  {#if groups.length}
    <div class="views" role="group" aria-label="Show terminals">
      <button type="button" aria-pressed={mode === 'state'} onclick={() => setMode('state')} data-testid="mobile-terminals-by-state">By state</button>
      <button type="button" aria-pressed={mode === 'project'} onclick={() => setMode('project')} data-testid="mobile-terminals-by-project">By project</button>
    </div>
  {/if}
  {#if places.length || runOpen}
    <button type="button" class="new" aria-expanded={runOpen} onclick={() => (runOpen = !runOpen)} data-testid="mobile-run-open">Run a command</button>
    {#if runOpen}<RunCommand {store} {places} {canRun} {onscopes} onrun={() => (runOpen = false)} />{/if}
  {/if}
  {#if !groups.length}
    <p class="empty muted">{store.listed ? 'No terminals are running.' : 'Looking…'}</p>
  {:else if mode === 'state'}
    {#if !cards.length}
      <p class="empty muted">No terminals are running.</p>
    {/if}
    <div
      class="sections"
      ontouchstart={() => (touching = true)}
      ontouchend={() => (touching = false)}
      ontouchcancel={() => (touching = false)}
    >
      {#each sections as section (section.id)}
        <div class="state-section" data-testid="mobile-terminal-section" data-section={section.id}>
          <h2 class="section-head">
            <button type="button" class="section-toggle" aria-expanded={!collapsed[section.id]} onclick={() => toggle(section.id)}
              data-testid="mobile-terminal-section-toggle">
              <span class="chev" aria-hidden="true">{collapsed[section.id] ? '›' : '⌄'}</span>
              <span class="section-title">{section.title}</span>
              <span class="count" data-testid="mobile-terminal-section-count">{section.cards.length}</span>
            </button>
          </h2>
          {#if !collapsed[section.id]}
            {@const slide = slides[section.id]}
            {#each section.cards as card (card.processId)}
              <div class="slot" animate:slide>
                <TerminalCard {card} now={store.now} look={store.look(card.processId)} preview={store.preview(card.processId)} onopen={(id) => store.open(id)} onmessages={(id) => store.showMessages(id)} />
              </div>
            {/each}
          {/if}
        </div>
      {/each}
    </div>
    {#if groups.some((h) => h.reachable && h.projects.some((g) => g.key && !g.cards.length))}
      <button type="button" class="new" onclick={() => setMode('project')} data-testid="mobile-terminals-start-in-project">
        New terminal in a project…
      </button>
    {/if}
  {:else}
  {#each groups as host (host.hostKey)}
    <div class="host" data-testid="mobile-terminal-host" data-host={host.hostKey}>
      {#if multiHost}
        <h2 class="host-name">{host.hostKey === LOCAL_HOST ? 'Your computer' : hostLabelOf(host.hostKey)}{#if !host.reachable}<span class="off">{' '}· offline</span>{/if}</h2>
      {/if}
      {#each host.projects as g (g.id)}
        <div class="project" data-testid="mobile-project" data-project={g.key ?? ''}>
          <h3>
            {#if onproject && g.key}
              <button type="button" class="pname open" onclick={() => onproject(g)} data-testid="mobile-project-open"
                aria-label="Open project {g.name}">{g.name} <span aria-hidden="true">›</span></button>
            {:else}
              <span class="pname">{g.name}</span>
            {/if}
            {#if g.waiting}<span class="waiting">{g.waiting} waiting</span>{/if}
            {#if g.key && g.cards.length && host.reachable}
              <button type="button" class="add" aria-label="New terminal in {g.name}" title="New terminal here"
                disabled={starting !== null} onclick={() => void start(g)} data-testid="mobile-new-terminal-more">+</button>
            {/if}
          </h3>
          {#each g.cards as card (card.processId)}
            <TerminalCard {card} now={store.now} hideHost look={store.look(card.processId)} preview={store.preview(card.processId)} onopen={(id) => store.open(id)} onmessages={(id) => store.showMessages(id)} />
          {/each}
          {#if !g.cards.length}
            <button type="button" class="new" disabled={starting !== null || !host.reachable} onclick={() => void start(g)}
              data-testid="mobile-new-terminal">
              {starting === g.id ? 'Starting…' : 'New terminal here'}
            </button>
          {/if}
          {#if errors[g.id]}
            <p class="error" role="alert" data-testid="mobile-new-terminal-error">{errors[g.id]}</p>
          {/if}
        </div>
      {/each}
    </div>
  {/each}
  {/if}
</section>

<style>
  .prompts {
    display: flex;
    flex-direction: column;
    gap: 10px;
  }

  .prompt-card {
    padding: 12px 14px;
    border-radius: 14px;
    background: var(--surface-raised);
    border: 1px solid var(--intent-warning, var(--border));
  }

  .prompt-card h3 {
    margin: 0 0 6px;
    font-size: 15px;
  }

  .views {
    display: flex;
    gap: 4px;
    padding: 3px;
    border-radius: 12px;
    background: var(--surface-raised);
    align-self: flex-start;
  }

  .views button {
    min-height: 36px;
    padding: 0 14px;
    border: none;
    border-radius: 9px;
    background: transparent;
    color: var(--text-muted);
    font: inherit;
    font-weight: 600;
  }

  .views button[aria-pressed='true'] {
    background: var(--bg-primary);
    color: var(--text-primary);
  }

  .sections {
    display: flex;
    flex-direction: column;
    gap: 16px;
  }

  .state-section {
    display: flex;
    flex-direction: column;
    gap: 8px;
  }

  .section-head {
    position: sticky;
    top: 0;
    z-index: 1;
    background: var(--bg-primary);
  }

  .section-toggle {
    display: flex;
    align-items: center;
    gap: 8px;
    width: 100%;
    min-height: 44px;
    padding: 0;
    border: none;
    background: transparent;
    color: var(--text-primary);
    font: inherit;
    font-size: 15px;
    font-weight: 700;
    text-align: left;
  }

  .chev {
    width: 14px;
    color: var(--text-muted);
  }

  .count {
    min-width: 22px;
    padding: 1px 7px;
    border-radius: 999px;
    background: var(--surface-raised);
    color: var(--text-muted);
    font-size: 13px;
    font-weight: 600;
    text-align: center;
  }

  .slot {
    display: flex;
    flex-direction: column;
  }

  .terminals {
    display: flex;
    flex-direction: column;
    gap: 20px;
  }

  .host {
    display: flex;
    flex-direction: column;
    gap: 16px;
  }

  .host-name {
    font-size: 13px;
    font-weight: 700;
    color: var(--text-muted);
  }

  .off {
    color: var(--intent-error);
  }

  .project {
    display: flex;
    flex-direction: column;
    gap: 8px;
  }

  h3 {
    display: flex;
    align-items: center;
    gap: 8px;
    min-height: 32px;
    font-size: 16px;
    font-weight: 650;
  }

  .pname {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .open {
    min-height: 44px;
    padding: 0;
    border: none;
    background: transparent;
    color: var(--text-primary);
    font: inherit;
    font-weight: 650;
    text-align: left;
  }

  .waiting {
    font-size: 13px;
    font-weight: 600;
    color: var(--intent-warning);
  }

  .add {
    margin-left: auto;
    width: 44px;
    height: 44px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font-size: 22px;
    line-height: 1;
  }

  .new {
    min-height: 52px;
    border-radius: 14px;
    border: 1px dashed var(--border);
    background: transparent;
    color: var(--text-primary);
    font: inherit;
    font-weight: 600;
  }

  .new:disabled,
  .add:disabled {
    opacity: 0.55;
  }

  .error {
    font-size: 14px;
    color: var(--intent-error);
  }

  .empty {
    text-align: center;
    margin-top: 20vh;
  }

  .muted {
    color: var(--text-muted);
  }
</style>
