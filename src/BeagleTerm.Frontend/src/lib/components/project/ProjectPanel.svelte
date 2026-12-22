<script lang="ts">
  /**
   * The project detail panel, the project view's counterpart of the Fleet panel: one project across every
   * host it lives on, in six sections — Timing, Agents, Resources, Tests & Builds, Features, Prompts. A modal
   * dialog over the window; Esc or the backdrop closes it, focus starts on the close button.
   *
   * It asks each of the project's hosts for that project in detail (`project:summary {hostKey, key}`, which
   * adds turns and commits) every few seconds while open, and shows the listing's answer until the first
   * detail lands. It decides nothing: every figure is the daemons'. Its unread notices are the daemons' post record
   * as this window follows it (`countsWithSharedRead`), never the detail's snapshot of it.
   */
  import { onMount, tick, untrack } from 'svelte';
  import { projectSummaryStore, PROJECT_DETAIL_POLL_MS } from '$lib/stores/project-summary.svelte';
  import { registerNavView, stepIndex, type NavAnswer } from '$lib/stores/view-nav';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { whileVisible } from '$lib/stores/page-visibility.svelte';
  import type { ProjectView } from '$lib/types/project-summary';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { agoText, countBadges, countsWithSharedRead, projectActivityState } from '$lib/utils/project-summary';
  import { notices } from '$lib/stores/posts.svelte';
  import { ACTIVITY_STATE_LABEL } from '$lib/utils/activity-state';
  import StateRing from '../StateRing.svelte';
  import ProjectTimingSection from './ProjectTimingSection.svelte';
  import ProjectAgentsSection from './ProjectAgentsSection.svelte';
  import ProjectResourcesSection from './ProjectResourcesSection.svelte';
  import ProjectChecksSection from './ProjectChecksSection.svelte';
  import ProjectFeaturesSection from './ProjectFeaturesSection.svelte';
  import ProjectPromptsSection from './ProjectPromptsSection.svelte';
  import UiActionButtons from '../UiActionButtons.svelte';
  import { actionRoute } from '$lib/stores/ui-actions-wiring';
  import { projectRootOf } from '$lib/utils/ui-actions';

  interface Props {
    /** The window's key of the project to show. */
    projectKey: string;
    onClose: () => void;
    /** Brings a terminal forward; false when this window does not show it. */
    onFocusTerminal?: (processId: string, hostKey: string) => boolean;
    /** The detail cadence (tests shorten it). */
    pollMs?: number;
  }

  let { projectKey, onClose, onFocusTerminal, pollMs = PROJECT_DETAIL_POLL_MS }: Props = $props();

  let closeBtn: HTMLButtonElement | undefined = $state();
  let now = $state(Date.now());
  let detailed = $state<ProjectView | null>(null);
  let detailAt = $state<number | null>(null);
  let errors = $state<string[]>([]);
  let loading = $state(false);
  let bodyEl: HTMLDivElement | undefined = $state();
  let destroyed = false;
  /** Where the keyboard was when the panel opened, for closing it. */
  const cameFrom = document.activeElement as HTMLElement | null;
  /** Whether a detail ask has been made: the listing landing late asks once, never in a loop. */
  let asked = false;

  const listed = $derived(projectSummaryStore.byKey(projectKey));
  const project = $derived(detailed ?? listed ?? null);
  const ring = $derived(project ? projectActivityState(project) : 'disconnected');

  async function loadDetail() {
    const base = listed ?? detailed;
    if (!base || loading) return;
    asked = true;
    loading = true;
    const key = projectKey;
    const result = await projectSummaryStore.detail(base);
    // The panel went on to another project while its hosts answered for this one.
    if (destroyed || key !== projectKey) return;
    loading = false;
    errors = result.errors;
    if (result.view) {
      detailed = result.view;
      detailAt = Date.now();
    }
  }

  // Another project in the same panel (next / previous): nothing of the last one stays on screen.
  let shownKey = untrack(() => projectKey);
  $effect.pre(() => {
    if (projectKey === shownKey) return;
    shownKey = projectKey;
    // The keyboard stays on the section it was on, now of the other project.
    const at = sections().findIndex((s) => s.contains(document.activeElement));
    if (at >= 0) void tick().then(() => (sections()[at] ?? closeBtn)?.focus());
    detailed = null;
    detailAt = null;
    errors = [];
    loading = false;
    asked = false;
  });

  /** Closed by the user: the keyboard goes back to where it was, else to the active desktop's front. */
  function close() {
    onClose();
    if (cameFrom && cameFrom !== document.body && cameFrom.isConnected) cameFrom.focus();
    else centerFocus.request(desktopStore.activeDesktopId);
  }

  // --- The leader's project commands (components/rail/leader-entry.ts) ---
  function sections(): HTMLElement[] {
    return [...(bodyEl?.querySelectorAll<HTMLElement>(':scope > section') ?? [])];
  }

  function stepSection(step: 1 | -1): NavAnswer {
    const all = sections();
    if (all.length === 0) return 'This project has nothing to show yet';
    const to = stepIndex(all.findIndex((s) => s.contains(document.activeElement)), step, all.length);
    if (to === null) return step === 1 ? 'This is the last section' : 'This is the first section';
    all[to].focus({ preventScroll: true });
    all[to].scrollIntoView({ block: 'nearest' });
  }

  /** The terminal of the row the keyboard is on, else the project's first one this window shows. */
  function goToTerminal(): NavAnswer {
    if (!project || project.terminals.length === 0) return 'This project has no terminal running';
    const on = document.activeElement?.closest<HTMLElement>('[data-process-id]')?.dataset.processId;
    const asked = on ? project.terminals.filter((t) => t.processId === on) : project.terminals;
    if (!asked.some((t) => onFocusTerminal?.(t.processId, t.hostKey))) return 'Its terminal is not on a desktop in this window';
  }

  onMount(() => registerNavView('project', {
    nextSection: () => stepSection(1),
    prevSection: () => stepSection(-1),
    terminal: goToTerminal
  }));

  onMount(() => {
    const stopList = projectSummaryStore.start();
    closeBtn?.focus();
    void loadDetail();
    // Neither runs while the window cannot be seen (minimized included): see whileVisible.
    const stopDetail = whileVisible(() => void loadDetail(), pollMs);
    const stopTick = whileVisible(() => { now = Date.now(); }, 1_000);
    const onKey = (e: KeyboardEvent) => {
      // Not the Esc that put the leader's menu away over the panel: the window took that one.
      if (e.key === 'Escape' && !e.defaultPrevented) {
        e.preventDefault();
        e.stopPropagation();
        close();
      }
    };
    window.addEventListener('keydown', onKey, { capture: true });
    return () => {
      destroyed = true;
      stopList();
      stopDetail();
      stopTick();
      window.removeEventListener('keydown', onKey, { capture: true });
    };
  });

  // The listing may land after the panel opened (opened from a deep link before the first poll).
  $effect(() => {
    if (listed && !asked) void loadDetail();
  });

  const hosts = $derived(project ? project.parts.map((p) => hostLabelOf(p.hostKey, p.hostLabel)).join(', ') : '');
  /** The project's actions (docs/features/ui-actions.md): on each host it is on, at its root there. */
  const actionPlaces = $derived((project?.parts ?? []).flatMap((p) => {
    const path = projectRootOf(p.summary);
    const sessionManagerId = actionRoute(p.hostKey);
    return path && sessionManagerId
      ? [{ key: `${p.hostKey}|${path}`, label: hostLabelOf(p.hostKey, p.hostLabel), place: { sessionManagerId, target: 'project' as const, path } }]
      : [];
  }));
  /** Hosts that could not answer: an empty panel says why rather than "nothing running". */
  const hostIssues = $derived(projectSummaryStore.hosts.filter((h) => h.error).map((h) => `${hostLabelOf(h.hostKey, h.label)}: ${h.error}`));
</script>

<div class="backdrop" role="presentation" onclick={(e) => { if (e.target === e.currentTarget) close(); }}>
  <div class="project-panel" role="dialog" aria-modal="true" aria-labelledby="project-panel-title" data-testid="project-panel">
    <header class="panel-head">
      <span class="ring-dot" aria-hidden="true"><StateRing state={ring} announce={false} /></span>
      <h2 id="project-panel-title">{project?.name ?? 'Project'}</h2>
      {#if project}
        <span class="summary" data-testid="project-panel-summary">
          {ACTIVITY_STATE_LABEL[ring]} · {countBadges(countsWithSharedRead(project, notices)).map((b) => b.label).join(' · ')}{hosts ? ` · on ${hosts}` : ''}
        </span>
      {/if}
      {#if detailAt !== null}<span class="as-of">updated {agoText(detailAt, now)}</span>{/if}
      <button type="button" class="icon-btn" onclick={() => void loadDetail()} disabled={loading}
        title="Ask the hosts again" aria-label="Refresh">⟳</button>
      <button data-panel-close type="button" class="icon-btn" bind:this={closeBtn} onclick={close}
        title="Close (Esc)" aria-label="Close project panel">✕</button>
    </header>

    {#if actionPlaces.length > 0}
      <div class="panel-actions" data-testid="project-panel-actions">
        {#each actionPlaces as a (a.key)}
          <UiActionButtons place={a.place} label={`Actions on ${a.label}`} />
        {/each}
      </div>
    {/if}

    {#if errors.length > 0}
      <div class="notice" role="alert" data-testid="project-panel-errors">{errors.join(' · ')}</div>
    {/if}

    <div class="panel-body" bind:this={bodyEl}>
      {#if !project}
        <p class="empty" data-testid="project-panel-empty">
          {projectSummaryStore.loaded ? 'This project has nothing running on any connected host now.' : 'Asking the hosts…'}
        </p>
        {#if hostIssues.length > 0}
          <p class="empty" data-testid="project-panel-host-issues">Not every host could say: {hostIssues.join(' · ')}</p>
        {/if}
      {:else}
        {#key project.key}
        <section tabindex="-1" aria-labelledby="pp-timing"><h3 id="pp-timing">Timing</h3>
          <ProjectTimingSection {project} {now} /></section>
        <section tabindex="-1" aria-labelledby="pp-agents"><h3 id="pp-agents">Agents</h3>
          <ProjectAgentsSection {project} {now} {onFocusTerminal} /></section>
        <section tabindex="-1" aria-labelledby="pp-resources"><h3 id="pp-resources">Resources</h3>
          <ProjectResourcesSection {project} /></section>
        <section tabindex="-1" aria-labelledby="pp-checks"><h3 id="pp-checks">Tests &amp; Builds</h3>
          <ProjectChecksSection {project} {now} /></section>
        <section tabindex="-1" aria-labelledby="pp-features"><h3 id="pp-features">Features</h3>
          <ProjectFeaturesSection {project} {now} /></section>
        <section class="wide" tabindex="-1" aria-labelledby="pp-prompts"><h3 id="pp-prompts">Prompts</h3>
          <ProjectPromptsSection {project} {now} {onFocusTerminal} /></section>
        {/key}
      {/if}
    </div>
  </div>
</div>

<style>
  .backdrop {
    position: fixed;
    inset: 0;
    z-index: 900;
    background: var(--scrim-overlay);
    display: flex;
    align-items: stretch;
    justify-content: center;
    padding: 24px;
  }

  .project-panel {
    display: flex;
    flex-direction: column;
    width: min(1100px, 100%);
    max-height: 100%;
    background: var(--surface-base);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 8px;
    font-family: var(--font-ui);
    overflow: hidden;
  }

  .panel-head {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 4px 12px;
    padding: 10px 14px;
    border-bottom: 1px solid var(--border);
  }

  /* The actions scripts added for this project; nothing is shown until a host says some apply. */
  .panel-actions {
    display: flex;
    flex-wrap: wrap;
    gap: 4px 8px;
    padding: 6px 14px;
    border-bottom: 1px solid var(--border);
  }

  .panel-actions:not(:has(button)) {
    display: none;
  }

  .ring-dot {
    position: relative;
    display: inline-block;
    width: 10px;
    height: 10px;
    border-radius: 50%;
  }

  h2 {
    margin: 0;
    font-size: var(--font-size);
    font-weight: 700;
  }

  .summary {
    font-size: var(--fs-meta);
    color: var(--text-muted);
    flex: 1;
    min-width: 0;
  }

  .as-of {
    font-size: var(--fs-meta);
    color: var(--text-subtle);
  }

  .icon-btn {
    background: none;
    border: none;
    color: var(--text-muted);
    cursor: pointer;
    font-size: 14px;
    padding: 2px 6px;
    border-radius: 4px;
  }

  .icon-btn:hover:not(:disabled) {
    background: var(--surface-hover);
    color: var(--text-primary);
  }

  .icon-btn:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }

  .notice {
    padding: 6px 14px;
    background: var(--intent-error-bg);
    color: var(--tx-error);
    font-size: var(--fs-meta);
  }

  .panel-body > section:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 4px;
    border-radius: 2px;
  }
  .panel-body {
    container-type: inline-size;
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(min(420px, 100%), 1fr));
    gap: 14px 20px;
    padding: 12px 14px 16px;
    overflow: auto;
  }

  .wide {
    grid-column: 1 / -1;
  }

  h3 {
    margin: 0 0 6px;
    font-size: var(--fs-label);
    font-weight: 700;
    text-transform: uppercase;
    letter-spacing: 0.05em;
    color: var(--text-muted);
  }

  .empty {
    margin: 0;
    color: var(--text-subtle);
    font-size: var(--fs-meta);
  }
</style>
