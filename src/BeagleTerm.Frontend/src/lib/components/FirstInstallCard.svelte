<script lang="ts">
  /**
   * A tab on an SSH host that has no session server yet: what would be sent there, and two answers of equal weight.
   * Once the user said yes, the same card shows the sending and still offers plain SSH.
   */
  import type { HostSetup } from '$lib/stores/connection.svelte';
  import { sizeText, TEXT } from '$lib/utils/first-install-text';

  interface Props {
    host: string;
    /** The question; absent while the helper is being sent. */
    setup?: HostSetup;
    /** What the connect is doing, while it is being sent. */
    progress?: string | null;
    onSend?: () => void;
    /** Absent once the helper is being put in place: it is installed then. */
    onPlain?: () => void;
  }

  let { host, setup, progress, onSend, onPlain }: Props = $props();
</script>

{#if setup}
  <section class="first" aria-label={TEXT.heading(host)} data-testid="first-install-card">
    <h3>{TEXT.heading(host)}</h3>
    <p>{TEXT.body(host, sizeText(setup))}</p>
    <div class="answers">
      <button type="button" data-testid="first-install-send" onclick={onSend}>
        <strong>{TEXT.send}</strong><span>{TEXT.sendGives}</span>
      </button>
      <button type="button" data-testid="first-install-plain" onclick={onPlain}>
        <strong>{TEXT.plain}</strong><span>{TEXT.plainGives}</span>
      </button>
    </div>
  </section>
{:else}
  <section class="first sending" aria-label={host} data-testid="first-install-sending">
    <p role="status">{progress ?? ''}</p>
    {#if onPlain}
      <button type="button" class="switch" data-testid="first-install-switch" onclick={onPlain}>{TEXT.switchToPlain}</button>
    {/if}
  </section>
{/if}

<style>
  .first {
    container-type: inline-size;
    margin: var(--spacing-xs);
    padding: var(--spacing-sm);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    background: var(--bg-secondary);
    color: var(--text-primary);
    font-size: 0.9em;
  }

  h3 {
    margin: 0 0 var(--spacing-xs);
    font-size: 1.05em;
    overflow-wrap: anywhere;
  }

  p {
    margin: 0 0 var(--spacing-sm);
    max-width: 70ch;
  }

  .answers {
    display: grid;
    grid-template-columns: 1fr 1fr;
    gap: var(--spacing-xs);
    max-width: 70ch;
  }

  @container (max-width: 420px) {
    .answers { grid-template-columns: 1fr; }
  }

  button {
    min-height: var(--tap);
    padding: var(--spacing-xs) var(--spacing-sm);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    background: var(--bg-tertiary);
    color: inherit;
    font: inherit;
    text-align: left;
    cursor: pointer;
  }

  .answers button {
    display: flex;
    flex-direction: column;
    gap: 2px;
  }

  .answers span { color: var(--fg-muted); }
  button:hover { border-color: var(--accent); }
  button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }

  .sending {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--spacing-sm);
  }

  .sending p { margin: 0; }
</style>
