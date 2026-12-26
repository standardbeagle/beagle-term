<script lang="ts">
  import { telemetryStore } from '$lib/stores/telemetry.svelte';
  import { clearOfEntry } from '$lib/actions/clear-of-entry';
  import TelemetryFieldList from './TelemetryFieldList.svelte';

  /**
   * The usage-statistics question (docs/privacy/telemetry.md). Shown while the backend says `ask`: once,
   * and again only after a major version that changed what is collected. It does not block the
   * window — it sits in a corner until answered or closed (the X: no answer, and not asked again) — and it shows a real payload, built by the same
   * code that sends, before anyone says yes.
   */
  let preview = $state<string | null>(null);
  let previewError = $state<string | null>(null);
  let busy = $state(false);

  /** The height of the text, of the area it scrolls in, and how far it is scrolled. */
  let textHeight = $state(0);
  let areaHeight = $state(0);
  let scrolled = $state(0);
  const scrolls = $derived(textHeight - areaHeight > 1);
  const more = $derived(textHeight - areaHeight - scrolled > 1);

  async function togglePreview() {
    if (preview !== null) { preview = null; return; }
    previewError = null;
    const out = await telemetryStore.preview();
    if (out.ok) preview = out.value.json;
    else previewError = out.error.message;
  }

  async function answer(allow: boolean) {
    busy = true;
    await telemetryStore.decide(allow);
    busy = false;
  }
</script>

<section class="consent" use:clearOfEntry role="dialog" aria-modal="false" aria-labelledby="telemetry-consent-title" data-testid="telemetry-consent">
  <header>
    <h2 id="telemetry-consent-title">Help improve BeagleTerm?</h2>
    <button data-panel-close type="button" class="x" aria-label="Close" title="Close" onclick={() => void telemetryStore.close()}
      data-testid="telemetry-close">&#x2715;</button>
  </header>
  <!-- The text scrolls; the question's answers never leave the screen, however short the window. -->
  <!-- svelte-ignore a11y_no_noninteractive_tabindex (a scrollable region must be reachable by keyboard) -->
  <div class="body" data-scroll-body data-testid="telemetry-text" role="region" aria-labelledby="telemetry-consent-title"
    tabindex={scrolls ? 0 : undefined} bind:clientHeight={areaHeight} onscroll={(e) => (scrolled = e.currentTarget.scrollTop)}>
  <div class="text" bind:clientHeight={textHeight}>
  <p class="lead">
    If you allow it, BeagleTerm sends a small summary once a day: counts and ranges, never what you type or see.
    It is off until you say yes.
  </p>

  <TelemetryFieldList />

  <button type="button" class="link" aria-expanded={preview !== null} onclick={togglePreview}
    data-testid="telemetry-preview-toggle">
    {preview === null ? 'See exactly what would be sent' : 'Hide the preview'}
  </button>
  {#if preview !== null}
    <pre class="preview" aria-label="Today's summary, exactly as it would be sent" data-testid="telemetry-preview">{preview}</pre>
  {/if}
  {#if previewError}<p class="note" role="status">{previewError}</p>{/if}

  <p class="small">
    The summary carries a random id, not tied to you, that you can reset, and that changes every 90 days.
    You can change your answer, read everything sent and delete it in Settings › Privacy.
    {#if telemetryStore.status && !telemetryStore.status.collectorLive}
      Nothing is sent yet: the collection service is not running, and your answer is kept for when it is.
    {/if}
  </p>
  </div>
  </div>

  <div class="actions" class:more>
    <button type="button" disabled={busy} onclick={() => answer(false)} data-testid="telemetry-decline">No thanks</button>
    <button type="button" class="primary" disabled={busy} onclick={() => answer(true)} data-testid="telemetry-allow">Allow</button>
  </div>
</section>

<style>
  .consent {
    position: fixed;
    right: 16px;
    /* Above the status bar, and never over a command bar or a chat's entry (clear-of-entry.ts). */
    bottom: var(--toast-bottom, 36px);
    z-index: 1900;
    width: min(440px, calc(100vw - 32px));
    max-height: var(--toast-max-height, calc(100vh - 84px));
    box-sizing: border-box;
    display: flex;
    flex-direction: column;
    padding: 16px 18px;
    background-color: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 8px;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }
  header { flex: none; display: flex; align-items: flex-start; justify-content: space-between; gap: 8px; margin-bottom: 6px; }
  h2 { margin: 0; font-size: 1.05em; font-weight: 600; }
  .body { flex: 1 1 auto; min-height: 0; overflow-y: auto; }
  .body:focus-visible { outline: 2px solid var(--accent); outline-offset: -2px; }
  /* Holds its paragraphs' margins, so its height is all there is to scroll. */
  .text { display: flow-root; }
  .lead { margin: 0 0 10px; }
  .small { margin: 10px 0; font-size: 0.85em; color: var(--text-muted); }
  .preview {
    max-height: 220px;
    overflow: auto;
    margin: 8px 0 0;
    padding: 8px;
    border: 1px solid var(--border);
    border-radius: 4px;
    font-size: 0.78em;
    white-space: pre;
  }
  .note { margin: 6px 0 0; }
  /* The text fades out while there is more of it below. */
  .actions.more::before {
    content: '';
    position: absolute;
    inset: auto 0 calc(100% + 1px); /* just above the line over the answers */
    height: 36px;
    background: linear-gradient(to top, var(--surface-raised), transparent);
    pointer-events: none;
  }
  .actions { position: relative; flex: none; display: flex; justify-content: flex-end; gap: 8px; padding-top: 10px; border-top: 1px solid var(--border); }
  button {
    font: inherit;
    padding: 6px 14px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--surface-raised);
    color: inherit;
    cursor: pointer;
  }
  button.primary { background: var(--accent); color: var(--text-on-accent); border-color: transparent; }
  button.link { border: none; background: none; padding: 0; color: var(--accent); text-decoration: underline; }
  button.x { flex: none; padding: 0 4px; border: none; background: none; color: var(--text-muted); }
  button.x:hover { color: var(--text-primary); }
  button:disabled { opacity: 0.6; cursor: default; }
</style>
