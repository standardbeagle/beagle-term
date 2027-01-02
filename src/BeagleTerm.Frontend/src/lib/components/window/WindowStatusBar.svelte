<script lang="ts">
  /** The status bar: what waits for the user, the agents, the running build, and the ⋯ menu with the panels. */
  import { menuKeys } from '$lib/utils/menu-keys';
  import StatusBar from '$lib/components/StatusBar.svelte';
  import BuildChip from '$lib/components/BuildChip.svelte';
  import ServicesLine from '$lib/components/ServicesLine.svelte';
  import { dockStore } from '$lib/stores/dock.svelte';
  import { DOCK_VIEWS, DOCK_VIEW_LABEL } from '$lib/utils/dock-columns';
  import AgentSummary from '$lib/components/AgentSummary.svelte';
  import type { GotoState } from '$lib/utils/goto-entries';
  import { consentQuestions } from '$lib/stores/consent-questions.svelte';
  import QuestionsPill from '$lib/components/QuestionsPill.svelte';
  import { portForwardStore } from '$lib/stores/port-forward.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { environmentStore } from '$lib/stores/environment.svelte';
  import { railStore } from '$lib/stores/rail.svelte';
  import type { Snippet } from 'svelte';
  import type { SidePanels } from '$lib/stores/side-panels.svelte';

  interface Props {
    panels: SidePanels;
    onNewSession: () => void;
    onFocusWork: (opts?: { restore?: boolean; executionId?: string }) => void;
    onGoto: (states: GotoState[]) => void;
    /** An item of the ⋯ menu that the window draws; `close` puts the menu away. */
    moreItems: Snippet<[close: () => void]>;
  }
  let { panels, onNewSession, onFocusWork, onGoto, moreItems }: Props = $props();

  /** The status bar's ⋯ menu: what the bar carried before it was pared down to state and the main entries. */
  let showMoreMenu = $state(false);
  let moreButton: HTMLButtonElement | undefined = $state();
  /** The foreground process's PowerShell, for the ⋯ menu's version line. */
  const foregroundEnv = $derived(environmentStore.getInfo(desktopStore.activeForegroundProcess?.sessionId));
  const closeMenu = () => { showMoreMenu = false; };
</script>

<StatusBar>
  {#snippet middleSlot()}
    <!-- A program that waits for Allow or Deny, which the user put off (ConsentDialog's Later). -->
    {#if consentQuestions.waiting.length > 0 && !consentQuestions.current}
      <button type="button" class="status-btn port-prompt" data-testid="status-consent-waiting"
        title="A program waits for you to allow or deny something. Click to answer."
        onclick={() => consentQuestions.reopen()}>
        <span class="port-dot" aria-hidden="true"></span>{consentQuestions.waiting.length === 1 ? '1 request waits' : `${consentQuestions.waiting.length} requests wait`} for your answer
      </button>
    {/if}
    <!-- A port waiting to be forwarded is a status item until it is answered (Decision 6). -->
    {#if portForwardStore.prompts.length > 0}
      {@const first = portForwardStore.prompts[0]}
      <button type="button" class="status-btn port-prompt" data-testid="status-port-prompt"
        title="A program is listening on a port that is not forwarded yet. Click to answer."
        onclick={() => panels.show('ports')}>
        <span class="port-dot" aria-hidden="true"></span>port {first.remotePort} wants forwarding{portForwardStore.prompts.length > 1 ? ` +${portForwardStore.prompts.length - 1}` : ''}
      </button>
    {/if}
  {/snippet}
  {#snippet rightSlot()}
    <!-- `! N need you` (every question, any host: the old top pill's words are in its tooltip) · `N working`. -->
    <QuestionsPill {onFocusWork} />
    <AgentSummary desktops={desktopStore.desktops} activeDesktopId={desktopStore.activeDesktopId} onOpen={onGoto} />
    <!-- The running build and what is coming: the app's update state, and a deploy pipeline's when one is set up. -->
    <BuildChip />
    <!-- The dock's line of services, while there is no dock to hold it. -->
    {#if !dockStore.drawn}<ServicesLine bar />{/if}
    <!-- The panels the bar used to carry, one click away. Settings and leaving are on the app menu (≡, rail). -->
    {#if dockStore.visible && dockStore.hiddenDocked.count > 0}
      {@const h = dockStore.hiddenDocked}
      <!-- Docked terminals in a column that is closed: how many, whether one needs you, and the way back. -->
      <button type="button" class="status-btn dock-hidden-btn" class:needs={h.needsUser > 0} data-testid="status-dock-hidden"
        data-count={h.count} data-needs={h.needsUser || undefined}
        title="Docked terminals, background work and tasks you hid in the dock. Click to show them again."
        onclick={() => { if (desktopStore.activeDesktopId) dockStore.showHidden(desktopStore.activeDesktopId); }}
      >{h.needsUser > 0 ? `${h.needsUser} in the dock ${h.needsUser === 1 ? 'needs' : 'need'} you` : `${h.count} hidden in the dock`}</button>
      <span class="status-separator">|</span>
    {/if}
    <span
      class="power-wrap"
      role="presentation"
      onfocusout={(e) => { if (!e.currentTarget.contains(e.relatedTarget as Node | null)) closeMenu(); }}
    >
      <button
        type="button"
        class="status-btn more-btn"
        class:active={showMoreMenu || panels.isOpen('files') || panels.isOpen('modules') || panels.isOpen('env')}
        data-testid="status-more"
        bind:this={moreButton}
        onclick={() => { showMoreMenu = !showMoreMenu; }}
        title="More: new session, ports, projects, file tree, dock, modules, environment"
        aria-label="More"
        aria-haspopup="menu"
        aria-expanded={showMoreMenu}
      >
        &#x22EF;
        {#if !dockStore.visible && dockStore.contentCount > 0}
          <span class="more-dot" data-testid="status-more-dock-dot" title="The hidden dock holds {dockStore.contentCount}"></span>
        {/if}
      </button>
      {#if showMoreMenu}
        <div class="power-menu more-menu" role="menu" tabindex="-1" aria-label="More" data-testid="status-more-menu"
          use:menuKeys={{ close: () => { closeMenu(); moreButton?.focus(); } }}>
          <button type="button" role="menuitem" class="new-session-btn" data-testid="status-menu-new"
            onclick={() => { closeMenu(); onNewSession(); }}>
            New session… <small>a terminal on this computer, WSL or SSH</small>
          </button>
          <button type="button" role="menuitemcheckbox" aria-checked={panels.isOpen('ports')} class="ports-btn" data-testid="status-menu-ports"
            onclick={() => { closeMenu(); panels.toggle('ports'); }}>
            Forwarded ports{#if portForwardStore.prompts.length > 0} <span class="ports-badge">{portForwardStore.prompts.length}</span>{/if}
            <small>this desktop</small>
          </button>
          <!-- Fleet and Projects are rail lenses (their one view; DesktopSidebar): the bar's buttons moved here. -->
          <button type="button" role="menuitem" class="projects-btn" data-testid="status-projects"
            onclick={() => { closeMenu(); railStore.showLens('projects'); }}
            title="Projects: your work by repository, with each project's live gauges">
            Projects <small>rail</small>
          </button>
          {@render moreItems(closeMenu)}
          <button type="button" role="menuitemcheckbox" aria-checked={panels.isOpen('files')} class="filetree-btn" data-testid="status-menu-filetree"
            onclick={() => { closeMenu(); panels.toggle('files'); }}>
            {panels.isOpen('files') ? 'Hide' : 'Show'} file tree <small>FS</small>
          </button>
          <button type="button" role="menuitemcheckbox" aria-checked={dockStore.visible} class="dock-toggle" data-testid="status-menu-dock"
            onclick={() => { closeMenu(); dockStore.toggleVisible(); }}>
            {dockStore.visible ? 'Hide' : 'Show'} the dock <small>docked terminals, tasks, background work · Ctrl+Shift+F</small>
          </button>
          {#each DOCK_VIEWS as v (v)}
            <button type="button" role="menuitemradio" aria-checked={dockStore.view === v} data-testid={`status-menu-dock-view-${v}`}
              onclick={() => { closeMenu(); dockStore.setView(v); }}>
              Dock: {DOCK_VIEW_LABEL[v].toLowerCase()} {#if dockStore.view === v}<small>now</small>{/if}
            </button>
          {/each}
          <!-- Jobs and terminals with no tile, among the docked terminals (dock-work.svelte.ts). -->
          <button type="button" role="menuitemcheckbox" class="dock-background-toggle" data-testid="status-menu-background"
            aria-checked={dockStore.visible && !dockStore.workHidden}
            onclick={() => {
              closeMenu();
              if (dockStore.visible && !dockStore.workHidden) dockStore.setWorkHidden(true);
              else { dockStore.setWorkHidden(false); if (!dockStore.visible) dockStore.open(); }
            }}>
            {dockStore.visible && !dockStore.workHidden ? 'Hide' : 'Show'} background work in the dock
            <small>commands, jobs, terminals with no tile{dockStore.backgroundItems > 0 ? ` · ${dockStore.backgroundItems}` : ''}</small>
          </button>
          <button type="button" role="menuitemcheckbox" aria-checked={panels.isOpen('modules')} class="mod-btn" data-testid="status-menu-modules"
            onclick={() => { closeMenu(); panels.toggle('modules'); }}>
            PowerShell modules <small>MOD</small>
          </button>
          <button type="button" role="menuitemcheckbox" aria-checked={panels.isOpen('env')} class="env-btn" data-testid="status-menu-env"
            onclick={() => { closeMenu(); panels.toggle('env'); }}>
            Environment variables <small>ENV</small>
          </button>
          <div class="more-info" role="none" data-testid="status-menu-ps-version">
            PowerShell {foregroundEnv?.powerShellVersion ?? '…'}
          </div>
        </div>
      {/if}
    </span>
  {/snippet}
</StatusBar>

<style>
  .port-prompt { display: inline-flex; align-items: center; gap: 6px; border: none; color: var(--fg-secondary); font-size: 1em; }
  .port-dot { width: 6px; height: 6px; border-radius: 50%; background: var(--intent-info); flex: none; }

  .ports-badge {
    margin-left: 4px;
    padding: 0 5px;
    border-radius: 999px;
    background: var(--accent-blue);
    color: var(--bg-primary);
    font-weight: 600;
    font-size: 0.85em;
  }

  .power-wrap { position: relative; display: inline-block; }
  .power-menu {
    position: absolute;
    right: 0;
    bottom: calc(100% + 6px);
    /* Over the toasts (9999), which share this corner and can stay for hours: the menu is what the user just opened. */
    z-index: 10001;
    min-width: 230px;
    max-width: calc(100vw - 16px);
    /* Its 15 rows are taller than a laptop's window at 200 % or a phone on its side: it scrolls, never leaves the top. */
    max-height: calc(100vh - 56px);
    overflow-y: auto;
    display: flex;
    flex-direction: column;
    background: var(--bg-secondary, #252526);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    box-shadow: 0 4px 16px rgba(0, 0, 0, 0.4);
    padding: 4px;
  }
  .power-menu :global(button) {
    flex: none;
    display: flex;
    flex-direction: column;
    align-items: flex-start;
    gap: 1px;
    padding: 6px 10px;
    background: transparent;
    border: none;
    border-radius: 3px;
    color: var(--fg-primary, inherit);
    font-size: 0.9em;
    cursor: pointer;
    text-align: left;
  }
  .power-menu :global(button):hover,
  .power-menu :global(button):focus-visible { background: var(--bg-hover, rgba(255, 255, 255, 0.08)); outline: none; }
  .power-menu small { color: var(--fg-muted); font-size: 0.8em; }
  .more-btn { position: relative; }
  .dock-hidden-btn.needs { color: var(--st-needs); font-weight: 600; }
  .more-dot {
    position: absolute;
    top: 1px;
    right: 1px;
    width: 6px;
    height: 6px;
    border-radius: 50%;
    background: var(--accent-blue);
  }
  .more-info {
    padding: 6px 10px 4px;
    border-top: 1px solid var(--border-color);
    margin-top: 2px;
    color: var(--fg-muted);
    font-size: 0.85em;
  }

  .status-separator {
    color: var(--border-color);
    margin: 0 var(--spacing-xs);
  }

  /* Shared with the components the bar holds (BuildChip). */
  :global(.status-btn) {
    padding: 2px 8px;
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-muted);
    font-family: inherit;
    font-size: 0.8em;
    font-weight: 500;
    cursor: pointer;
    transition: all 0.15s;
  }

  :global(.status-btn:hover) {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
  }

  :global(.status-btn.active) {
    background-color: var(--bg-tertiary);
    color: var(--fg-primary);
    border-color: var(--accent-blue);
  }
</style>
