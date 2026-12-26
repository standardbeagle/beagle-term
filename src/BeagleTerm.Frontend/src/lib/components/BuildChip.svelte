<script lang="ts">
  /**
   * The status bar's build chip and its panel (docs/features/build-status.md): which build is running and what is
   * coming. Plain — the short commit — unless changes wait or an update needs the user; then it takes the accent.
   * It never raises anything: no toast, no notice, no sound. The daemon owns the data (build-status.svelte.ts); the
   * update lifecycle is the update store's, and its acts are offered here as they are on the ≡ menu.
   */
  import When from '$lib/components/When.svelte';
  import { onMount, tick } from 'svelte';
  import { portal } from '$lib/actions/portal';
  import { buildStatusStore } from '$lib/stores/build-status.svelte';
  import { updateStore } from '$lib/stores/update.svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import {
    ago, buildsDiffer, channelLine, chipModel, deployErrorText, pendingReason, runningBuild, shortDate, updateLine,
    type BuildInfo, type DeployChange
  } from '$lib/utils/build-status';

  const RELEASES_URL = 'https://github.com/standardbeagle/beagle-term/releases';

  let buttonEl = $state<HTMLButtonElement | undefined>(undefined);
  let panelEl = $state<HTMLDivElement | undefined>(undefined);
  let confirming = $state(false);
  let copied = $state(false);

  const status = $derived(buildStatusStore.status);
  const update = $derived(updateStore.state);
  const chip = $derived(chipModel(status, update));
  const build = $derived(runningBuild(status));
  const deploy = $derived(status?.deploy ?? null);
  const updText = $derived(updateLine(update, build));
  const open = $derived(buildStatusStore.panelOpen);

  onMount(() => buildStatusStore.start());

  $effect(() => {
    if (open) {
      confirming = false;
      copied = false;
      void tick().then(() => panelEl?.focus({ preventScroll: true }));
    }
  });

  function buildLine(b: BuildInfo | null): string {
    if (!b) return 'unknown';
    return [b.version, b.shortCommit, shortDate(b.commitDate)].filter(Boolean).join(' · ');
  }

  function openLink(url: string | null) {
    if (url) void tryRequest('browser:openExternal', { url });
  }

  function label(c: DeployChange): string {
    return c.number ? `#${c.number} ${c.title}` : c.title;
  }

  async function updateAct() {
    if (update.manualUpgradeCommand) {
      try {
        await navigator.clipboard.writeText(update.manualUpgradeCommand);
        copied = true;
      } catch {
        copied = false;
      }
      return;
    }
    if (update.phase === 'available') updateStore.download();
    else if (update.phase === 'ready') {
      // Asked again only when something is lost.
      if (update.endsSessions && !confirming) { confirming = true; return; }
      updateStore.apply();
    } else if (update.phase === 'idle' || update.phase === 'error') updateStore.check();
  }

  const updateActLabel = $derived(
    build?.channel === 'development' ? null
      : update.manualUpgradeCommand && update.availableVersion ? (copied ? 'Copied — paste it in a terminal' : 'Copy the upgrade command')
      : update.phase === 'available' ? 'Download'
      : update.phase === 'ready' ? (confirming ? 'Restart now? Local sessions end' : 'Restart to update')
      : update.phase === 'idle' || update.phase === 'error' ? 'Check now'
      : null
  );

  function onPanelKeydown(e: KeyboardEvent) {
    if (e.key === 'Escape') {
      e.preventDefault();
      e.stopPropagation();
      buildStatusStore.closePanel();
      buttonEl?.focus({ preventScroll: true });
    }
  }

  function onFocusOut(e: FocusEvent) {
    const to = e.relatedTarget as Node | null;
    if (to && (panelEl?.contains(to) || buttonEl?.contains(to))) return;
    buildStatusStore.closePanel();
  }

  const place = $derived.by(() => {
    void open;
    if (!buttonEl) return { right: 8, bottom: 32 };
    const r = buttonEl.getBoundingClientRect();
    return { right: Math.max(4, Math.round(window.innerWidth - r.right)), bottom: Math.round(window.innerHeight - r.top + 4) };
  });
</script>

<button
  type="button"
  class="status-btn build-chip"
  class:accent={chip.accent}
  data-testid="build-chip"
  title={chip.title}
  aria-haspopup="dialog"
  aria-expanded={open}
  bind:this={buttonEl}
  onclick={() => buildStatusStore.togglePanel()}
>
  {chip.label}
</button>
<span class="status-separator">|</span>

{#if open}
  <div
    class="build-panel"
    role="dialog"
    aria-label="Build and updates"
    tabindex="-1"
    data-testid="build-panel"
    style="right: {place.right}px; bottom: {place.bottom}px"
    bind:this={panelEl}
    use:portal
    onkeydown={onPanelKeydown}
    onfocusout={onFocusOut}
  >
    <header>
      <strong>BeagleTerm {build?.version ?? update.currentVersion}</strong>
      <button data-panel-close type="button" class="close" aria-label="Close" onclick={() => buildStatusStore.closePanel()}>×</button>
    </header>

    <section>
      {#if channelLine(build)}
        <div class="row" data-testid="build-channel">{channelLine(build)}</div>
      {/if}
      <div class="row" data-testid="build-running">
        <span class="k">Running</span><span class="v mono">{buildLine(build)}</span>
      </div>
      {#if buildsDiffer(status)}
        <div class="row" data-testid="build-daemon">
          <span class="k">Session server</span><span class="v mono">{buildLine(status?.daemon ?? null)}</span>
        </div>
      {/if}
      {#if updText}
        <div class="row" data-testid="build-update">
          <span class="k">Updates</span>
          <span class="v">{updText}</span>
          {#if updateActLabel}
            <button type="button" class="act" class:danger={update.phase === 'ready'} onclick={updateAct}
              disabled={update.phase === 'downloading' || update.phase === 'checking'}
              onblur={() => { confirming = false; }}>{updateActLabel}</button>
          {/if}
        </div>
      {/if}
    </section>

    {#if deploy}
      {#if deploy.pending.length > 0}
        <section data-testid="build-pending">
          <h4>Changes waiting ({deploy.pending.length})</h4>
          <ul>
            {#each deploy.pending as p (p.number ?? p.commit ?? p.title)}
              <li class="state-{p.state}">
                {#if p.url}
                  <button type="button" class="link" onclick={() => openLink(p.url)}>{label(p)}</button>
                {:else}
                  <span>{label(p)}</span>
                {/if}
                <span class="reason" data-testid="build-pending-reason">{pendingReason(p)}</span>
              </li>
            {/each}
          </ul>
        </section>
      {:else}
        <section><div class="muted" data-testid="build-pending-none">Nothing waiting to deploy.</div></section>
      {/if}

      {#if deploy.describesRunning === false}
        <section><div class="muted" data-testid="build-mismatch">
          The deploy status describes {deploy.deployedCommit?.slice(0, 7) ?? 'another build'}, not the one running here.
        </div></section>
      {:else if deploy.changes.length > 0}
        <section data-testid="build-new">
          <h4>New in this build</h4>
          <ul>
            {#each deploy.changes as c (c.number ?? c.commit ?? c.title)}
              <li>
                {#if c.url}
                  <button type="button" class="link" onclick={() => openLink(c.url)}>{label(c)}</button>
                {:else}
                  <span>{label(c)}</span>
                {/if}
              </li>
            {/each}
          </ul>
        </section>
      {/if}

      <footer class="muted" data-testid="build-source">
        {#if deploy.summary}<div>{deploy.summary}</div>{/if}
        <div>
          {deploy.source ?? 'Deploy status'}{#if ago(deploy.updatedAt)}{' '}· as of <When at={deploy.updatedAt}>{ago(deploy.updatedAt)}</When>{/if}
          {#if deploy.stale}<span class="stale" data-testid="build-stale">{' '}· may be out of date</span>{/if}
        </div>
      </footer>
    {:else if update.phase !== 'disabled' && build}
      <footer class="muted">
        <button type="button" class="link" onclick={() => openLink(`${RELEASES_URL}/tag/v${build.version}`)}>What's new in {build.version}</button>
      </footer>
    {/if}

    {#if status?.deployError}
      <footer class="muted" data-testid="build-deploy-error">{deployErrorText(status.deployError)}</footer>
    {/if}
  </div>
{/if}

<style>
  .build-chip {
    font-family: var(--font-mono, monospace);
  }
  .build-chip.accent {
    color: var(--accent);
    border-color: var(--accent);
    font-weight: 600;
  }
  .build-panel {
    position: fixed;
    z-index: 1000;
    width: min(440px, calc(100vw - 16px));
    max-height: min(70vh, 560px);
    overflow-y: auto;
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 6px;
    box-shadow: 0 6px 24px rgba(0, 0, 0, 0.35);
    padding: 8px 12px 10px;
    font-size: 0.85rem;
    outline: none;
  }
  header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    margin-bottom: 6px;
  }
  .close {
    background: none;
    border: none;
    color: var(--fg-muted);
    font-size: 1.1rem;
    cursor: pointer;
  }
  section { padding: 4px 0; border-top: 1px solid var(--border-color); }
  h4 { margin: 4px 0; font-size: 0.8rem; font-weight: 600; color: var(--fg-secondary); }
  .row { display: flex; gap: 8px; align-items: baseline; padding: 2px 0; flex-wrap: wrap; }
  .k { color: var(--fg-muted); min-width: 92px; }
  .v { flex: 1; }
  .mono { font-family: var(--font-mono, monospace); }
  ul { list-style: none; margin: 0; padding: 0; }
  li { display: flex; flex-direction: column; padding: 3px 0; }
  .reason { color: var(--fg-muted); font-size: 0.78rem; }
  li.state-ci-failed .reason { color: var(--ansi-red); }
  li.state-ready .reason, li.state-deploying .reason { color: var(--ansi-green); }
  .link {
    background: none;
    border: none;
    padding: 0;
    color: var(--fg-primary);
    text-align: left;
    cursor: pointer;
    text-decoration: underline;
    text-decoration-color: var(--border-color);
    font: inherit;
  }
  .act {
    padding: 1px 8px;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    background: transparent;
    color: var(--fg-primary);
    cursor: pointer;
    font-size: 0.8rem;
  }
  .act.danger { color: var(--ansi-red); border-color: var(--ansi-red); }
  .muted { color: var(--fg-muted); font-size: 0.78rem; padding-top: 4px; }
  .stale { color: var(--ansi-yellow); }
</style>
