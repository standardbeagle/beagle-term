<script lang="ts">
  /** Brings the remote branch to the one here. The remote does it only if it still is where the user saw it. */
  import type { GitClient } from '$lib/stores/git';
  import type { HistoryPreview, RemoteCopy } from './git-history';
  import { pushConfirm, pushLabel, pushRefusalText, pushText } from './history-push';

  interface Props {
    preview: HistoryPreview;
    copy: RemoteCopy;
    client: GitClient;
    connected: boolean;
    busy: boolean;
    /** The remote branch may have moved: read it again. With its name when it was pushed. */
    onSettled: (pushed: string | null) => void;
  }

  let { preview, copy, client, connected, busy, onSettled }: Props = $props();

  let working = $state(false);
  let problem = $state<{ text: string; gitSaid: string | null; fetch: boolean } | null>(null);
  /** What the user was asked about. Anything else on screen is asked about again. */
  let asked = $state<string | null>(null);

  const shown = $derived(`${preview.branch} ${preview.head} ${copy.name} ${copy.tip} ${copy.unseen}`);
  const question = $derived(pushConfirm(copy));
  const asking = $derived(question !== null && asked === shown);
  const can = $derived(connected && !busy && !working);

  async function push(): Promise<void> {
    if (!can) return;
    if (question !== null && !asking) { asked = shown; return; }
    working = true;
    problem = null;
    const outcome = await client.call<Record<string, unknown>>('git:historyPush',
      { branch: preview.branch, head: preview.head, name: copy.name, tip: copy.tip });
    working = false;
    asked = null;
    if (!outcome.ok) problem = { text: `${outcome.error.message} Fetch to see whether it was pushed.`, gitSaid: null, fetch: true };
    else if (outcome.value.refusal) {
      const refusal = String(outcome.value.refusal);
      problem = {
        text: pushRefusalText(refusal, copy.name), gitSaid: typeof outcome.value.message === 'string' ? outcome.value.message || null : null,
        fetch: refusal === 'remote-moved' || refusal === 'outcome-unknown',
      };
    }
    onSettled(problem === null ? copy.name : null);
  }

  async function fetch(): Promise<void> {
    if (!can) return;
    working = true;
    const outcome = await client.call('git:fetch', { remote: copy.remote, prune: true });
    working = false;
    problem = outcome.ok ? null : { text: `The fetch failed: ${outcome.error.message}`, gitSaid: null, fetch: true };
    onSettled(null);
  }
</script>

<div class="push" class:warn={asking}>
  <p>{pushText(copy)}</p>
  {#if copy.commits.length}
    <details open={asking}>
      <summary>Commits that a push takes off {copy.name}</summary>
      <ul>
        {#each copy.commits as c (c.hash)}
          <li><code>{c.hash.slice(0, 7)}</code> {c.subject} <span>by {c.author}{c.seen ? '' : ', never in your branch here'}</span></li>
        {/each}
        {#if copy.replaces > copy.commits.length}<li>and {copy.replaces - copy.commits.length} more</li>{/if}
      </ul>
    </details>
  {/if}
  {#if problem}
    <div class="problem" role="alert">{problem.text}{#if problem.gitSaid}<pre>{problem.gitSaid}</pre>{/if}
      {#if problem.fetch}<button type="button" disabled={!can} onclick={() => void fetch()}>Fetch</button>{/if}
    </div>
  {/if}
  {#if asking}<p role="alert">{question}</p>{/if}
  <button type="button" disabled={!can} onclick={() => void push()}>{working ? 'Working…' : asking ? 'Push all the same' : pushLabel(copy)}</button>
  {#if asking}<button type="button" onclick={() => { asked = null; }}>Cancel</button>{/if}
</div>

<style>
  .push { margin: 10px 0; padding: 6px 8px; border: 1px solid var(--border); border-radius: 4px; }
  .warn, .problem { border-color: var(--intent-warning); }
  .problem { margin: 6px 0; }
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
