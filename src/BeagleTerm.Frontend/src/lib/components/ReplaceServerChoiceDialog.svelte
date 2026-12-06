<script lang="ts">
  /**
   * Replace (all) older session servers: what each host would stop, and when to do it.
   *
   * Every host is listed with what its DAEMON says runs there — the count, how many are working or waiting for you, and
   * each terminal by name and place ("claude in ~/work/core/agnt — working"). Three choices, applied to every host:
   * Replace when idle (the default and the focused button: the daemon waits, with no deadline, until no terminal is
   * working or waiting for input), Replace now — stops N terminals, and Keep older server. See `replace-choice.svelte.ts`.
   */
  import { untrack } from 'svelte';
  import { focusTrap } from '$lib/utils/focus-trap';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { hostWords, replaceNowLabel, type ReplaceChoiceHost } from '$lib/utils/server-replacement';
  import type { ReplaceChoice } from '$lib/stores/replace-choice.svelte';

  interface Props {
    hosts: readonly ReplaceChoiceHost[];
    onChoose: (choice: ReplaceChoice) => void;
    /** Esc: nothing is replaced and nothing is dismissed. */
    onClose: () => void;
  }

  let { hosts, onChoose, onClose }: Props = $props();

  let idleRef: HTMLButtonElement | undefined = $state();
  const many = $derived(hosts.length > 1);
  const nowLabel = $derived(replaceNowLabel(hosts));
  const legacy = $derived(hosts.some((h) => h.preview?.legacy));

  // The recommended choice has the focus: it is also the safe one — it never stops work in progress.
  $effect(() => {
    if (!idleRef) return;
    const asked = idleRef;
    untrack(() => centerFocus.claimDialog(asked));
    return () => centerFocus.releaseDialog(asked);
  });

  function handleKeyDown(event: KeyboardEvent) {
    if (event.key === 'Escape') {
      event.preventDefault();
      onClose();
    }
  }
</script>

<div
  class="overlay"
  onkeydown={handleKeyDown}
  role="dialog"
  aria-modal="true"
  aria-label="Replace session server"
  tabindex="-1"
  data-testid="replace-choice-dialog"
  use:focusTrap
>
  <div class="card">
    <h2>
      {many ? `Replace the session servers on ${hosts.length} hosts?` : `Replace the session server on ${hosts[0]?.label}?`}
    </h2>
    <p class="lead">
      This app has a newer build. Replacing a session server stops every terminal running on it, agents included.
    </p>

    <ul class="hosts">
      {#each hosts as h (h.key)}
        {@const words = hostWords(h)}
        <li class="host" data-testid="replace-choice-host" data-connection={h.key}>
          <div class="host-head">
            <span class="host-label">{h.label}</span>
            <span class="summary" data-testid="replace-choice-summary">{words.summary}</span>
          </div>
          {#if words.lines.length > 0}
            <ul class="terminals">
              {#each words.lines as line, i (i)}
                <li data-testid="replace-choice-terminal">{line}</li>
              {/each}
              {#if words.more > 0}
                <li class="more">and {words.more} more</li>
              {/if}
            </ul>
          {/if}
        </li>
      {/each}
    </ul>

    <p class="note">
      <strong>Drain, then replace</strong>: new terminals wait for the update while running ones continue — with no
      deadline — until no terminal is working or waiting for you. Then the server is replaced and work continues on the
      new one: the terminals that waited start there. The Inbox and the host show each phase (Drain, Replace, Continue),
      and you can cancel it there.
      {#if legacy}
        An older server cannot wait by itself, so BeagleTerm watches it for as long as the app stays open.
      {/if}
    </p>
    <div class="actions">
      <button type="button" class="keep-btn" data-testid="replace-choice-keep" onclick={() => onChoose('keep')}>
        Keep older server
      </button>
      <span class="spacer"></span>
      <button type="button" class="now-btn" data-testid="replace-choice-now" onclick={() => onChoose('now')}>
        {nowLabel}
      </button>
      <button
        bind:this={idleRef}
        type="button"
        class="idle-btn"
        data-testid="replace-choice-idle"
        onclick={() => onChoose('idle')}
      >
        Drain, then replace
      </button>
    </div>
  </div>
</div>

<style>
  .overlay {
    position: fixed;
    inset: 0;
    z-index: 2000;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }

  .card {
    background-color: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 24px 32px;
    max-width: 560px;
    width: 90%;
    max-height: 85vh;
    overflow-y: auto;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }

  h2 {
    margin: 0 0 12px;
    font-size: 1.1em;
    font-weight: 600;
    color: var(--text-primary);
  }

  .lead {
    margin: 0 0 12px;
    font-size: 0.85em;
    color: var(--text-primary);
    border-left: 3px solid var(--intent-warning);
    padding-left: 10px;
  }

  .hosts {
    list-style: none;
    margin: 0 0 12px;
    padding: 0;
    display: flex;
    flex-direction: column;
    gap: 8px;
  }

  .host {
    border: 1px solid var(--border);
    border-radius: 6px;
    padding: 8px 10px;
  }

  .host-head {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    gap: 8px;
  }

  .host-label {
    font-weight: 600;
    font-size: 0.9em;
    color: var(--text-primary);
    overflow-wrap: anywhere;
  }

  .summary {
    font-size: 0.8em;
    color: var(--text-muted);
  }

  .terminals {
    margin: 4px 0 0;
    padding-left: 18px;
    font-size: 0.8em;
    color: var(--text-primary);
  }

  .terminals .more {
    color: var(--text-muted);
    list-style: none;
  }

  .note {
    margin: 0 0 10px;
    font-size: 0.75em;
    color: var(--text-muted);
  }

  .actions {
    display: flex;
    flex-wrap: wrap;
    justify-content: flex-end;
    gap: 8px;
  }

  .actions .spacer {
    flex: 1;
  }

  button {
    padding: 6px 14px;
    border-radius: 4px;
    font-size: 0.9em;
    cursor: pointer;
    border: 1px solid var(--border);
  }

  .keep-btn {
    background-color: transparent;
    color: var(--text-primary);
  }

  .keep-btn:hover {
    background-color: var(--surface-hover);
  }

  .now-btn {
    background-color: transparent;
    color: var(--intent-error);
    border-color: var(--intent-error);
  }

  .now-btn:hover {
    background-color: color-mix(in srgb, var(--intent-error) 12%, transparent);
  }

  .idle-btn {
    background-color: var(--accent);
    color: var(--text-on-accent);
    border-color: var(--accent);
    font-weight: 500;
  }
</style>
