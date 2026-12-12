<script lang="ts">
  /**
   * Which build of the phone app this is, in Settings, so the user can confirm they are current (`app-update.ts`).
   * The computer's build is shown beside it only when the two differ.
   */
  import { shortBuild, type UpdateState } from '../app-update';

  interface Props {
    info: UpdateState;
    /** There is a move between builds to show. */
    news?: boolean;
    /** ...that the user has not looked at yet (a dot). */
    unseen?: boolean;
    onwhatsnew?: () => void;
  }

  let { info, news = false, unseen = false, onwhatsnew }: Props = $props();

  function when(iso: string | null): string {
    if (!iso) return '';
    const d = new Date(iso);
    if (Number.isNaN(d.getTime())) return '';
    return d.toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' });
  }

  // The computer's BUILD ({build, builtAt}), not a host name: the computer is only ever called
  // "Your computer" here, so nothing below prints a host.
  const computerBuild = $derived(info.host);
  const differs = $derived(!!computerBuild && computerBuild.build !== info.own);
  const words = $derived(
    info.status === 'pending'
      ? 'Update pending: the new version did not load yet. Refresh to try again.'
      : info.status === 'ready'
        ? 'A new version is ready. It loads by itself when you finish what you are typing.'
        : info.status === 'updated'
          ? 'Updated just now.'
          : info.host
            ? 'Up to date.'
            : ''
  );
</script>

<section class="build" data-testid="mobile-build" data-update={info.status}>
  <h2>App version</h2>
  <p class="row">
    <span class="label">This app</span>
    <code data-testid="mobile-build-own">{shortBuild(info.own)}</code>
    {#if info.ownBuiltAt}<span class="time">{when(info.ownBuiltAt)}</span>{/if}
  </p>
  {#if differs && computerBuild}
    <p class="row">
      <span class="label">Your computer</span>
      <code data-testid="mobile-build-host">{shortBuild(computerBuild.build)}</code>
      {#if computerBuild.builtAt}<span class="time">{when(computerBuild.builtAt)}</span>{/if}
    </p>
  {/if}
  {#if words}<p class="words" role="status">{words}</p>{/if}
  {#if news && onwhatsnew}
    <button type="button" class="whats-new" onclick={onwhatsnew} data-testid="mobile-whats-new-open" data-unseen={unseen || undefined}>
      What's new{#if unseen}<span class="dot" aria-label="not yet seen"></span>{/if}
    </button>
  {/if}
</section>

<style>
  .build {
    display: flex;
    flex-direction: column;
    gap: 6px;
    padding: 12px;
    border-radius: 12px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
  }

  h2 {
    font-size: 13px;
    font-weight: 650;
    letter-spacing: 0.04em;
    text-transform: uppercase;
    color: var(--text-muted);
  }

  .row {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    gap: 8px;
    font-size: 15px;
  }

  .label {
    min-width: 7.5em;
  }

  code {
    font-family: ui-monospace, 'SF Mono', Menlo, Consolas, monospace;
    font-size: 14px;
  }

  .whats-new {
    align-self: flex-start;
    display: inline-flex;
    align-items: center;
    gap: 8px;
    min-height: 44px;
    padding: 0 16px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-overlay);
    color: var(--text-primary);
    font-size: 16px;
  }

  .dot {
    width: 8px;
    height: 8px;
    border-radius: 50%;
    background: var(--accent, var(--intent-info));
  }

  .time,
  .words {
    color: var(--text-muted);
    font-size: 14px;
  }
</style>
