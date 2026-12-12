<script lang="ts">
  /**
   * Every terminal on every host the phone can reach, grouped by host and then project (`terminals-model.ts`): any
   * of them opens to its screen and compose box, whatever its state. A project with nothing running offers "New
   * terminal here" — the host's daemon starts the user's shell in the project's folder (`store.newTerminal`); the
   * web host allows that only with the Full terminal scope, and says so when it refuses.
   */
  import { hostLabelOf } from '$lib/utils/host-name';
  import { LOCAL_HOST } from '../inbox-model';
  import type { MobileInboxStore } from '../mobile-inbox.svelte';
  import type { ProjectGroup } from '../terminals-model';
  import TerminalCard from './TerminalCard.svelte';
  import ConsolePromptCard from './ConsolePromptCard.svelte';

  interface Props {
    store: MobileInboxStore;
    /** Opens a project's own screen (its terminals, messages and summary, in a sheet). */
    onproject?: (g: ProjectGroup) => void;
  }

  let { store, onproject }: Props = $props();
  const groups = $derived(store.terminals);
  /** Console commands waiting on a prompt: answered right here, above the terminals they block. */
  const prompts = $derived(store.consolePrompts);
  const multiHost = $derived(groups.length > 1);
  let starting = $state<string | null>(null);
  let errors = $state<Record<string, string>>({});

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

<section class="terminals" data-testid="mobile-terminals" aria-label="Terminals">
  {#if prompts.length}
    <div class="prompts" data-testid="mobile-terminal-prompts">
      {#each prompts as p (p.id)}
        <div class="prompt-card">
          <h3>Waiting for input{#if p.hostKey !== LOCAL_HOST}<span class="off"> · {hostLabelOf(p.hostKey)}</span>{/if}</h3>
          <ConsolePromptCard {store} post={p} />
        </div>
      {/each}
    </div>
  {/if}
  {#if !groups.length}
    <p class="empty muted">{store.listed ? 'No terminals are running.' : 'Looking…'}</p>
  {/if}
  {#each groups as host (host.hostKey)}
    <div class="host" data-testid="mobile-terminal-host" data-host={host.hostKey}>
      {#if multiHost}
        <h2 class="host-name">{host.hostKey === LOCAL_HOST ? 'Your computer' : hostLabelOf(host.hostKey)}{#if !host.reachable}<span class="off"> · offline</span>{/if}</h2>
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
            <TerminalCard {card} now={store.now} preview={store.preview(card.processId)} onopen={(id) => store.open(id)} />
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
    letter-spacing: 0.04em;
    text-transform: uppercase;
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
