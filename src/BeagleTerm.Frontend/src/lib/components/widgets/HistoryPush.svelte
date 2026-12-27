<script lang="ts">
  /** Brings the remote branch to the one here. The remote does it only if it still is where the user saw it. */
  import type { GitClient } from '$lib/stores/git';
  import type { HistoryPreview } from './git-history';
  import { pushConfirm, pushLabel, pushText, type Pusher } from './history-push.svelte';

  interface Props {
    preview: HistoryPreview;
    pusher: Pusher;
    client: GitClient;
    connected: boolean;
    busy: boolean;
    /** The remote branch may have moved: read it again. */
    onSettled: () => void;
  }

  let { preview, pusher, client, connected, busy, onSettled }: Props = $props();

  /** What the user was asked about. Anything else on screen is asked about again. */
  let asked = $state<string | null>(null);

  const copy = $derived(preview.remoteCopy);
  const outcome = $derived(pusher.outcomeFor(preview));
  const shown = $derived(copy && `${preview.branch} ${preview.head} ${copy.name} ${copy.tip} ${copy.unseen}`);
  const question = $derived(copy && pushConfirm(copy));
  const asking = $derived(!!question && asked === shown);
  const can = $derived(connected && !busy && !pusher.working);

  async function push(): Promise<void> {
    if (!can || !copy) return;
    if (question && !asking) { asked = shown; return; }
    asked = null;
    const settled = onSettled;
    await pusher.push(client, preview, copy);
    settled();
  }

  async function fetch(): Promise<void> {
    if (!can || !outcome) return;
    const settled = onSettled;
    await pusher.fetch(client, outcome);
    settled();
  }
</script>

{#if outcome}
  <div class="push" class:warn={outcome.problem !== null} role={outcome.problem === null ? 'status' : 'alert'}>
    {#if outcome.problem !== null && outcome.head !== preview.head}<span>When your branch was at <code>{outcome.head.slice(0, 7)}</code>:</span>{/if}
    <span>{outcome.problem ?? `Pushed to ${outcome.name}.`}</span>
    {#if outcome.gitSaid}<pre>{outcome.gitSaid}</pre>{/if}
    {#if outcome.fetch}<button type="button" disabled={!can} onclick={() => void fetch()}>Fetch</button>{/if}
    {#if outcome.problem !== null}<button type="button" data-panel-close onclick={() => pusher.close()}>Close</button>{/if}
  </div>
{/if}
{#if copy}
  <div class="push" class:warn={asking}>
    <p>{pushText(copy)}</p>
    {#if copy.commits.length}
      <details open={asking}>
        <summary>Commits that a push takes off {copy.name}</summary>
        <ul>
          {#each copy.commits as c (c.hash)}
            <li><code>{c.hash.slice(0, 7)}</code> {c.subject} <span>by {c.author}{c.seen ? '' : ', not known from your branch here'}</span></li>
          {/each}
          {#if copy.replaces > copy.commits.length}<li>and {copy.replaces - copy.commits.length} more</li>{/if}
        </ul>
      </details>
    {/if}
    {#if asking}<p role="alert">{question}</p>{/if}
    <button type="button" disabled={!can} onclick={() => void push()}>{pusher.working ? 'Working…' : asking ? 'Push all the same' : pushLabel(copy)}</button>
    {#if asking}<button type="button" onclick={() => { asked = null; }}>Cancel</button>{/if}
  </div>
{/if}

<style>
  .push { margin: 10px 0; padding: 6px 8px; border: 1px solid var(--border); border-radius: 4px; }
  .warn { border-color: var(--intent-warning); }
  p { margin: 0 0 6px; }
  details { margin-bottom: 6px; }
  ul { margin: 4px 0; padding-left: 18px; }
  li { overflow-wrap: anywhere; }
  li span { color: var(--text-muted); }
  pre { margin: 6px 0; white-space: pre-wrap; overflow-wrap: anywhere; }
  button {
    background: var(--surface-raised);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    padding: 1px 8px;
    cursor: pointer;
  }
  button:disabled { opacity: 0.5; cursor: default; }
  button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
</style>
