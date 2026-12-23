<script lang="ts">
  /**
   * The app-wide header line for hosts on an older session server.
   *
   * After an upgrade every connected host is found running the previous build. That is one
   * question for the user, so it is asked once, above every desktop — not as a banner on whichever
   * tab happens to be open, which hid it on every other desktop and asked it once per host. The
   * button is the same act as the Inbox's Replace all (`replaceChoice.ask`, the one owner: it shows
   * what each host would stop and asks when); while it runs it shows progress, a host waiting for
   * its terminals to go idle is listed with Keep older server, it disappears when nothing is left,
   * and a host whose replace failed stays listed with its own Retry.
   */
  import { connectionStore, describeOlderServer } from '$lib/stores/connection.svelte';
  import { replaceChoice } from '$lib/stores/replace-choice.svelte';
  import { shutdownAlerts } from '$lib/stores/shutdown-alerts.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { headerReplaceModel } from '$lib/utils/server-replacement';
  import { nameList } from '$lib/utils/notification-coalesce';

  // One owner per host. While the host's DAEMON holds a replace plan, the shutdown alert is that host's banner — it is
  // the daemon's live state, with the choices that apply to it — and this bar says nothing about the host: neither an
  // offer nor its waiting/progress line. Both used to render, so a host draining for a replace read as two banners that
  // could disagree, and one of them outlived the plan. Once the plan ends the alert goes and this bar speaks for the host
  // again (a host still on the older build). A failed replace is always shown: it has its own Retry.
  const ownedByAlert = (key: string) => shutdownAlerts.get(key)?.action === 'replace';
  const older = $derived(
    [...connectionStore.olderServers.keys()]
      .filter((key) => !ownedByAlert(key))
      .map((key) => ({ key, label: hostLabelOf(key) }))
  );
  const items = $derived(
    [...connectionStore.replacements.values()]
      .filter((i) => i.phase === 'failed' || !ownedByAlert(i.key))
      .map((i) => ({ ...i, label: hostLabelOf(i.key) }))
  );
  const model = $derived(headerReplaceModel(older, items));

  const summary = $derived.by(() => {
    if (!model) return '';
    if (model.progress) {
      return `Replacing session servers — ${model.progress.settled} of ${model.progress.total} done`;
    }
    if (model.offer.length > 0) {
      const n = model.offer.length;
      return n === 1
        ? `${model.offer[0].label} is running an older session server`
        : `${n} hosts are running an older session server`;
    }
    if (model.failed.length === 0) {
      const w = model.waiting;
      return w.length === 1
        ? `${w[0].label} will be replaced once its terminals are idle`
        : `${nameList(w.map((x) => x.label))} will be replaced once their terminals are idle`;
    }
    const f = model.failed.length;
    return f === 1
      ? `Replacing the server on ${model.failed[0].label} failed`
      : `Replacing failed on ${nameList(model.failed.map((x) => x.label))}`;
  });

  function runPrimary() {
    if (!model || model.primary.kind === 'progress') return;
    if (model.primary.kind === 'keep') {
      for (const k of model.primary.keys) connectionStore.cancelPendingReplace(k);
      return;
    }
    void replaceChoice.ask(model.primary.keys);
  }

  function keepAll() {
    for (const h of model?.offer ?? []) connectionStore.dismissOlderServer(h.key);
  }
</script>

{#if model}
  <div
    class="replace-bar"
    class:failed={model.failed.length > 0 && !model.progress}
    role="status"
    aria-live="polite"
    data-testid="replace-servers-bar"
  >
    <span class="icon" aria-hidden="true">{model.progress ? '↻' : '!'}</span>
    <span class="summary" title={summary}>{summary}</span>
    <button
      type="button"
      class="primary"
      data-testid="replace-servers-primary"
      disabled={model.primary.kind === 'progress' || replaceChoice.checking}
      aria-busy={model.primary.kind === 'progress' || replaceChoice.checking}
      title={model.primary.title}
      aria-label="{model.primary.label}. {model.primary.title}"
      onclick={runPrimary}
    >{model.primary.label}</button>
    {#if model.offer.length > 0 && !model.progress}
      <button
        type="button"
        class="secondary"
        title="Keep the older servers for now. Each host asks again on its next connect."
        onclick={keepAll}
      >Keep</button>
    {/if}
    <details class="hosts">
      <summary aria-label="Show hosts">Details</summary>
      <ul>
        {#each model.failed as f (f.key)}
          <li class="host failed" data-testid="replace-servers-failed">
            <span class="text"><strong>{f.label}</strong>: {f.error}</span>
            <button
              type="button"
              title="Try replacing the session server on {f.label} again"
              onclick={() => void replaceChoice.ask([f.key])}
            >Retry</button>
            <button
              type="button"
              title="Hide this failure"
              onclick={() => connectionStore.dismissReplaceFailure(f.key)}
            >Dismiss</button>
          </li>
        {/each}
        {#each model.offer as h (h.key)}
          {@const notice = connectionStore.getOlderServer(h.key)}
          <li class="host">
            <span class="text">{notice ? describeOlderServer(h.label, notice) : h.label}</span>
            {#if !model.progress}
              <button
                type="button"
                title="Replace the session server on {h.label} only"
                onclick={() => void replaceChoice.ask([h.key])}
              >Replace…</button>
            {/if}
          </li>
        {/each}
        {#each model.waiting as w (w.key)}
          <li class="host" data-testid="replace-servers-waiting">
            <span class="text"><strong>{w.label}</strong>: replaces once its terminals are idle</span>
            <button
              type="button"
              title="Cancel the replace and keep the older server on {w.label}, with everything running on it"
              onclick={() => connectionStore.cancelPendingReplace(w.key)}
            >Keep older server</button>
          </li>
        {/each}
        {#each items.filter((i) => i.phase === 'sent' || i.phase === 'running') as i (i.key)}
          <li class="host">
            <span class="text"><strong>{i.label}</strong>: replacing…</span>
          </li>
        {/each}
      </ul>
    </details>
  </div>
{/if}

<style>
  .replace-bar {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 8px;
    padding: 4px 10px;
    border-bottom: 1px solid var(--border);
    background: color-mix(in srgb, var(--intent-warning) 12%, var(--surface-raised));
    color: var(--text-primary);
    font-size: var(--fs-meta, 0.85em);
  }

  .replace-bar.failed {
    background: color-mix(in srgb, var(--intent-error) 12%, var(--surface-raised));
  }

  .icon {
    font-weight: 700;
    color: var(--intent-warning);
  }

  .replace-bar.failed .icon {
    color: var(--intent-error);
  }

  .summary {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  button {
    font: inherit;
    padding: 1px 10px;
    border-radius: 4px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    cursor: pointer;
  }

  button.primary {
    background: var(--accent);
    color: var(--on-accent);
    border-color: transparent;
  }

  button:disabled {
    cursor: progress;
    opacity: 0.8;
  }

  button:focus-visible,
  summary:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }

  /* Inline while closed; open, the list takes its own full-width row under the line. */
  .hosts[open] {
    flex-basis: 100%;
  }

  .hosts summary {
    cursor: pointer;
    /* The bar is tinted: muted text on it is under 4.5:1 in the dark theme. */
    color: var(--text-primary);
    width: max-content;
  }

  .hosts ul {
    list-style: none;
    margin: 4px 0 2px;
    padding: 0;
    display: flex;
    flex-direction: column;
    gap: 4px;
  }

  .host {
    display: flex;
    align-items: baseline;
    gap: 6px;
  }

  .host .text {
    flex: 1;
    min-width: 0;
  }

  .host.failed strong {
    color: var(--intent-error);
  }
</style>
