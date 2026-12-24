<script lang="ts">
  /**
   * The Backlog lens: each host's queue of agent sessions (claude / agy terminals), by project. The
   * host's daemon owns the queue and starts its items as capacity frees; this lens shows what it
   * said and sends the user's acts — add, move, re-prioritise, remove, retry, pause — through
   * `backlogStore`. Nothing here decides order or admission.
   *
   * One block per host the window lists (this computer first): a header with the global
   * Pause/Resume and "running N of M", then one section per project that has items, each with its
   * own pause and Add. A row leads with its state — a neutral "queued" chip while it waits, the
   * rail's orb once it runs — and carries the shared activity ring (activity-state.ts) so a running
   * agent that needs the user reads exactly as it does on its tile.
   */
  import { onMount, tick } from 'svelte';
  import { backlogStore, type BacklogHost } from '$lib/stores/backlog.svelte';
  import { projectRegistry } from '$lib/stores/project-registry.svelte';
  import { createListFocus } from '$lib/utils/list-focus.svelte';
  import { railStore } from '$lib/stores/rail.svelte';
  import { registerNavView, stepIndex, type NavAnswer, type NavContext } from '$lib/stores/view-nav';
  import { pressShowTerminal, showTerminal } from '$lib/stores/show-terminal';
  import { humanClock } from '$lib/stores/human-clock.svelte';
  import { whyAge } from '$lib/utils/activity-why';
  import { hostLabelOf } from '$lib/utils/host-name';
  import {
    BACKLOG_AGENTS,
    BACKLOG_PRIORITIES,
    MAX_PROMPT_CHARS,
    MAX_TITLE_CHARS,
    PRIORITY_LABEL,
    attemptsText,
    backlogActivityState,
    backlogAsk,
    backlogDetail,
    backlogItemLabel,
    backlogOrb,
    backlogStateWord,
    canRetry,
    groupByProject,
    hasTerminal,
    isEnded,
    moveTarget,
    worktreeText,
    runningText,
    leaseText,
    lastChosen,
    sourceBadge,
    sourceStatusText,
    type BacklogSourceInfo,
    type BacklogAgent,
    type BacklogItem,
    type BacklogPriority,
    type BacklogSection
  } from '$lib/utils/backlog';
  import { pickerProjectsOf } from '$lib/stores/picker-projects';
  import type { PickerChoice, PickerHost } from '$lib/utils/project-picker';
  import ProjectPicker from '../ProjectPicker.svelte';
  import StateRing from '../StateRing.svelte';
  import StateOrb from './StateOrb.svelte';
  import RailIcon from './rail-icons.svelte';

  interface Props {
    onFocusWork?: () => void;
    onLeave?: () => void;
  }

  let { onFocusWork, onLeave }: Props = $props();

  const hosts = $derived(backlogStore.hosts);
  const multiHost = $derived(hosts.length > 1 || hosts.some((h) => h.hostKey !== 'local'));

  function sectionsOf(h: BacklogHost): BacklogSection[] {
    const names = new Map(projectRegistry.all.filter((p) => p.hostKey === h.hostKey).map((p) => [p.daemonKey, p.name]));
    return groupByProject(h.hostKey, Object.values(h.items), h.paused.projects, (k) => names.get(k));
  }

  /** The inline Add form: at the lens top (asks for host and project) or in one project's section. */
  interface AddForm {
    /** `top`, or the section's key. */
    at: string;
    hostKey: string;
    project: string;
    prompt: string;
    agent: BacklogAgent;
    priority: BacklogPriority;
    /** The user chose the agent or the priority in this form: another project no longer changes them. */
    setByHand: boolean;
    title: string;
    busy: boolean;
    error: string | null;
  }

  let form = $state<AddForm | null>(null);
  let error = $state<string | null>(null);
  /** Item ids with an act in flight: their buttons wait for the answer. */
  let busy = $state<Record<string, boolean>>({});
  let rootEl: HTMLDivElement | undefined = $state();

  const pickerProjects = $derived(form || sourceForm ? pickerProjectsOf(hosts) : []);

  /** The hosts with a backlog, and the last one added to when it is away now. */
  function pickerHosts(chosen: string): PickerHost[] {
    const keys = hosts.map((h) => h.hostKey);
    return (keys.includes(chosen) ? keys : [...keys, chosen])
      .map((key) => ({ key, label: hostLabelOf(key), reachable: keys.includes(key) }));
  }

  /** Listed by its host, which does not offer it any more. One the registry has not heard of (its host is away) is kept. */
  const notOffered = (hostKey: string, project: string) =>
    projectRegistry.all.some((p) => p.hostKey === hostKey && p.daemonKey === project && !p.offered);

  /** Opens as the user last chose; a section's own Add names its host and project. */
  function openForm(at: string, place?: PickerChoice) {
    form = { at, ...lastChosen(hosts, place, notOffered), setByHand: false, prompt: '', title: '', busy: false, error: null };
    void tick().then(() => rootEl?.querySelector<HTMLTextAreaElement>('[data-testid="backlog-add-prompt"]')?.focus());
  }

  /** The project chosen in the form, with the agent and priority last used for it. */
  function choosePlaceOf(c: PickerChoice) {
    if (form) Object.assign(form, form.setByHand || !c.project ? c : lastChosen(hosts, c));
  }

  function openTopForm() {
    openForm('top');
  }

  function setFormAgent(value: string) {
    if (form && (BACKLOG_AGENTS as readonly string[]).includes(value)) Object.assign(form, { agent: value, setByHand: true });
  }

  function setFormPriority(value: string) {
    if (form && (BACKLOG_PRIORITIES as readonly string[]).includes(value)) Object.assign(form, { priority: value, setByHand: true });
  }

  async function submit(e: SubmitEvent) {
    e.preventDefault();
    const f = form;
    if (!f || f.busy) return;
    if (!f.prompt.trim()) {
      f.error = 'Write what the agent should do.';
      return;
    }
    if (!f.project) {
      f.error = 'Choose a project.';
      return;
    }
    f.busy = true;
    f.error = null;
    const refused = await backlogStore.add({
      hostKey: f.hostKey,
      project: f.project,
      prompt: f.prompt,
      agent: f.agent,
      priority: f.priority,
      title: f.title.trim() || undefined
    });
    if (form !== f) return;
    if (refused) {
      f.busy = false;
      f.error = refused;
      return;
    }
    form = null;
  }

  async function run(item: BacklogItem, hostKey: string, what: string, doIt: () => Promise<string | null>) {
    if (busy[item.id]) return;
    busy = { ...busy, [item.id]: true };
    error = null;
    const refused = await doIt();
    const { [item.id]: _done, ...rest } = busy;
    busy = rest;
    if (refused) error = `Couldn't ${what} "${item.title}" on ${hostLabelOf(hostKey)}: ${refused}.`;
  }

  function move(section: BacklogSection, item: BacklogItem, direction: 'up' | 'down') {
    const target = moveTarget(section.items, item.id, direction);
    if (!target) return;
    void run(item, section.hostKey, 'move', () => backlogStore.reorder(section.hostKey, item.id, target));
  }

  function remove(section: BacklogSection, item: BacklogItem) {
    // A queued item's prompt exists nowhere else; a started one's terminal keeps running.
    const note = item.state === 'running' || item.state === 'starting' ? ' Its terminal keeps running.' : '';
    if (!confirm(`Remove "${item.title}" from the backlog?${note}`)) return;
    void run(item, section.hostKey, 'remove', () => backlogStore.remove(section.hostKey, item.id));
  }

  function retry(section: BacklogSection, item: BacklogItem) {
    void run(item, section.hostKey, 'retry', () => backlogStore.retry(section.hostKey, item.id));
  }

  function setPriority(section: BacklogSection, item: BacklogItem, priority: BacklogPriority) {
    if (priority === item.priority) return;
    void run(item, section.hostKey, 'change the priority of', () => backlogStore.setPriority(section.hostKey, item.id, priority));
  }

  async function clearEnded(hostKey: string) {
    error = null;
    const refused = await backlogStore.clearEnded(hostKey);
    if (refused) error = `Couldn't clear finished items on ${hostLabelOf(hostKey)}: ${refused}.`;
  }

  async function togglePause(hostKey: string, paused: boolean, project?: string, name?: string) {
    error = null;
    const refused = paused ? await backlogStore.resume(hostKey, project) : await backlogStore.pause(hostKey, project);
    if (refused) error = `Couldn't ${paused ? 'resume' : 'pause'} ${name ?? 'the backlog'} on ${hostLabelOf(hostKey)}: ${refused}.`;
  }

  /** A question's age ticks only while one is listed. */
  const asking = $derived(backlogStore.hosts.some((h) => Object.values(h.items).some((i) => backlogAsk(i) !== null)));
  $effect(() => (asking ? humanClock.acquire() : undefined));

  /** Its terminal in front, wherever it is: one the backlog started is on no desktop until someone opens it. */
  async function openTerminal(item: BacklogItem) {
    const processId = item.processId;
    if (!processId) return;
    error = await pressShowTerminal(processId, () => showTerminal(processId));
    if (!error) onFocusWork?.();
  }

  // --- Sources (DESIGN.md §8): another tracker's ready work, imported into a project's queue ----------

  interface SourceForm {
    hostKey: string;
    project: string;
    kind: string;
    settings: Record<string, string>;
    agent: BacklogAgent;
    busy: boolean;
    error: string | null;
  }

  let sourceForm = $state<SourceForm | null>(null);
  /** Hosts whose Sources list is open. */
  let sourcesOpen = $state<Record<string, boolean>>({});

  function openSourceForm(h: BacklogHost) {
    sourceForm = {
      hostKey: h.hostKey,
      project: lastChosen(hosts, { hostKey: h.hostKey }, notOffered).project,
      kind: h.sourceKinds[0]?.kind ?? '',
      settings: {},
      agent: 'claude',
      busy: false,
      error: null
    };
    sourcesOpen = { ...sourcesOpen, [h.hostKey]: true };
  }

  function kindOf(h: BacklogHost, kind: string) {
    return h.sourceKinds.find((k) => k.kind === kind);
  }

  async function submitSource(e: SubmitEvent, h: BacklogHost) {
    e.preventDefault();
    const f = sourceForm;
    if (!f || f.busy) return;
    if (!f.project) {
      f.error = 'Choose a project.';
      return;
    }
    const missing = kindOf(h, f.kind)?.settings.find((x) => x.required && !f.settings[x.name]?.trim());
    if (missing) {
      f.error = `Fill in ${missing.name}.`;
      return;
    }
    f.busy = true;
    f.error = null;
    const settings = Object.fromEntries(Object.entries(f.settings).map(([k, v]) => [k, v.trim()]).filter(([, v]) => v !== ''));
    const refused = await backlogStore.addSource({ hostKey: f.hostKey, project: f.project, kind: f.kind, settings, agent: f.agent });
    if (sourceForm !== f) return;
    if (refused) {
      f.busy = false;
      f.error = refused;
      return;
    }
    sourceForm = null;
  }

  async function removeSource(h: BacklogHost, src: BacklogSourceInfo) {
    if (!confirm(`Stop importing from ${src.kind} into ${src.projectName}? Its queued items leave the backlog; the tasks stay in ${src.kind}.`)) return;
    error = null;
    const refused = await backlogStore.removeSource(h.hostKey, src.id);
    if (refused) error = `Couldn't remove the ${src.kind} source on ${hostLabelOf(h.hostKey)}: ${refused}.`;
  }

  function sourceName(src: BacklogSourceInfo): string {
    const where = Object.entries(src.settings).filter(([k]) => k !== 'web').map(([, v]) => v).join(' · ');
    return where ? `${src.kind} ${where}` : src.kind;
  }

  // --- The selected item: one roving tab stop over every host's items, as the Inbox has (§5.3) ----------

  interface Row { key: string; section: BacklogSection; item: BacklogItem }
  const rowKey = (hostKey: string, itemId: string) => `${hostKey}|${itemId}`;
  const rows = $derived<Row[]>(hosts.flatMap((h) => sectionsOf(h).flatMap((section) =>
    section.items.map((item) => ({ key: rowKey(h.hostKey, item.id), section, item })))));
  let stopKey = $state<string | null>(null);
  const stop = $derived(rows.some((r) => r.key === stopKey) ? stopKey : (rows[0]?.key ?? null));

  async function focusKey(key: string) {
    stopKey = key;
    await tick();
    rootEl?.querySelector<HTMLElement>(`[data-backlog-key="${CSS.escape(key)}"]`)?.focus();
  }

  const listFocus = createListFocus({
    root: () => rootEl,
    keys: () => rows.map((r) => r.key),
    current: () => stopKey,
    focus: (key) => void focusKey(key)
  });

  function handleRowKeydown(e: KeyboardEvent, key: string) {
    // Keys on a row's own buttons and priority list are theirs.
    if (e.target !== e.currentTarget || e.ctrlKey || e.metaKey || e.altKey || e.shiftKey) return;
    const at = rows.findIndex((r) => r.key === key);
    let next: Row | undefined;
    switch (e.key) {
      case 'ArrowDown': next = rows[Math.min(at + 1, rows.length - 1)]; break;
      case 'ArrowUp': next = rows[Math.max(at - 1, 0)]; break;
      case 'Home': next = rows[0]; break;
      case 'End': next = rows[rows.length - 1]; break;
      case 'Enter': {
        e.preventDefault();
        const said = showTerminalOf(rows[at]);
        if (said) railStore.notice(said);
        return;
      }
      default: return;
    }
    e.preventDefault();
    if (next) void focusKey(next.key);
  }

  function showTerminalOf(row: Row | undefined): NavAnswer {
    if (!row) return;
    if (!hasTerminal(row.item)) return `"${row.item.title}" has no terminal: it is ${backlogStateWord(row.item)}`;
    void openTerminal(row.item);
  }

  // --- The leader's Backlog commands (leader-entry.ts): the row's own acts, on the selected row ---
  const NOTHING = 'Nothing in the backlog';

  async function step(by: 1 | -1): Promise<NavAnswer> {
    if (rows.length === 0) return nothing();
    const to = stepIndex(rows.findIndex((r) => r.key === stopKey), by, rows.length);
    await focusKey(to === null ? stop! : rows[to].key);
    if (to === null) return by === 1 ? 'This is the last item' : 'This is the first item';
  }

  /** An empty backlog still takes the keyboard (Add when there is one), so Esc leaves it. */
  function nothing(): NavAnswer {
    if (!focusFirst()) rootEl?.focus();
    return NOTHING;
  }

  /** Act on the selected item. One the user cannot see selected is selected first, never acted on. */
  async function onSelected(ctx: NavContext, act: (row: Row) => NavAnswer): Promise<NavAnswer> {
    const row = rows.find((r) => r.key === stop);
    if (!row) return nothing();
    if (!listFocus.holds(ctx.fromSearch)) {
      await focusKey(row.key);
      return `Selected "${row.item.title}". Give the command again to act on it.`;
    }
    if (busy[row.item.id]) return `"${row.item.title}" is still being changed`;
    return act(row);
  }

  function moveSelected({ section, item }: Row, direction: 'up' | 'down'): NavAnswer {
    if (item.state !== 'queued') return `"${item.title}" is ${backlogStateWord(item)}: only a queued item moves`;
    if (!moveTarget(section.items, item.id, direction)) return `"${item.title}" cannot move further ${direction}`;
    move(section, item, direction);
  }

  onMount(() => registerNavView('backlog', {
    open: () => (rows.length === 0 ? nothing() : void focusKey(stop!)),
    next: () => step(1),
    prev: () => step(-1),
    terminal: (ctx) => onSelected(ctx, showTerminalOf),
    up: (ctx) => onSelected(ctx, (r) => moveSelected(r, 'up')),
    down: (ctx) => onSelected(ctx, (r) => moveSelected(r, 'down')),
    retry: (ctx) => onSelected(ctx, (r) =>
      canRetry(r.item) ? retry(r.section, r.item) : `"${r.item.title}" is ${backlogStateWord(r.item)}: there is nothing to retry`),
    remove: (ctx) => onSelected(ctx, (r) =>
      r.item.state === 'starting' ? `"${r.item.title}" is starting: remove it once it runs` : remove(r.section, r.item)),
    pauseProject: (ctx) => onSelected(ctx, ({ section: s }) => void togglePause(s.hostKey, s.paused, s.project, s.name)),
    pauseHost: () => {
      // The selected item's host; with one host, or nothing queued, there is no doubt which.
      const key = rows.find((r) => r.key === stop)?.section.hostKey ?? hosts[0]?.hostKey;
      const h = hosts.find((x) => x.hostKey === key);
      if (!h) return nothing();
      if (stop) void focusKey(stop);
      void togglePause(h.hostKey, h.paused.global);
    },
    add: () => (hosts.length === 0 ? nothing() : openTopForm())
  }));

  export function focusFirst(): boolean {
    if (stop) {
      void focusKey(stop);
      return true;
    }
    const first = rootEl?.querySelector<HTMLElement>('button:not(:disabled), select, textarea, input');
    first?.focus();
    return !!first;
  }

  export function hasFocus(): boolean {
    return !!rootEl?.contains(document.activeElement);
  }

  function handleKeydown(e: KeyboardEvent) {
    if (e.key !== 'Escape') return;
    e.preventDefault();
    if (form) {
      form = null;
      return;
    }
    if (sourceForm) {
      sourceForm = null;
      return;
    }
    onLeave?.();
  }
</script>

<!-- svelte-ignore a11y_no_static_element_interactions (Esc leaves the lens; the keys bubble from its controls) -->
<div class="backlog" bind:this={rootEl} data-testid="backlog-lens" tabindex="-1"
  onkeydown={handleKeydown} onfocusin={listFocus.onfocusin} onfocusout={listFocus.onfocusout}>
  <div class="top">
    <button
      type="button"
      class="act"
      data-testid="backlog-add-top"
      disabled={hosts.length === 0}
      title={hosts.length === 0 ? 'No connected host keeps a backlog' : 'Queue an agent session in a project'}
      onclick={openTopForm}
    ><RailIcon name="plus" /> Add to backlog</button>
  </div>

  {#if form?.at === 'top'}
    {@render addForm(true)}
  {/if}

  {#if error}
    <p class="error" role="alert" data-testid="backlog-error">{error}</p>
  {/if}

  {#if hosts.length === 0}
    <div class="empty" data-testid="backlog-empty">
      <span>No connected host keeps a backlog yet.</span>
    </div>
  {/if}

  {#each hosts as h (h.hostKey)}
    {@const sections = sectionsOf(h)}
    <section class="host" aria-label={`Backlog on ${hostLabelOf(h.hostKey)}`} data-testid="backlog-host" data-host={h.hostKey}>
      <div class="sec">
        <span>{multiHost ? hostLabelOf(h.hostKey) : 'Backlog'}</span>
        <span class="n" data-testid="backlog-running">{runningText(h)}</span>
        <span class="line"></span>
        <button
          type="button"
          class="toggle"
          class:paused={h.paused.global}
          aria-pressed={h.paused.global}
          data-testid="backlog-pause-global"
          title={h.paused.global ? 'Resume starting items on this host' : 'Stop starting new items on this host'}
          onclick={() => void togglePause(h.hostKey, h.paused.global)}
        ><RailIcon name={h.paused.global ? 'play' : 'pause'} /> {h.paused.global ? 'Resume' : 'Pause'}</button>
        {#if Object.values(h.items).some(isEnded)}
          <button
            type="button"
            class="toggle"
            data-testid="backlog-clear-ended"
            title="Forget finished and failed items on this host (their terminals and worktrees are not touched)"
            onclick={() => void clearEnded(h.hostKey)}
          >Clear finished</button>
        {/if}
      </div>
      {#if h.paused.global || h.capacity?.text}
        <p class="host-line" data-testid="backlog-capacity">
          {[h.paused.global ? 'paused: nothing new starts' : null, h.capacity?.text].filter(Boolean).join(' · ')}
        </p>
      {/if}
      {#if h.sourceKinds.length > 0}
        <div class="sources" data-testid="backlog-sources">
          <div class="srchead">
            <button
              type="button"
              class="toggle"
              aria-expanded={!!sourcesOpen[h.hostKey]}
              data-testid="backlog-sources-toggle"
              onclick={() => (sourcesOpen = { ...sourcesOpen, [h.hostKey]: !sourcesOpen[h.hostKey] })}
            ><span class="chev" class:open={sourcesOpen[h.hostKey]}><RailIcon name="chev" /></span> Sources ({h.sources.length})</button>
            <button
              type="button"
              class="icon"
              aria-label="Add a source"
              title="Import ready work from another tracker into a project"
              data-testid="backlog-source-add"
              onclick={() => openSourceForm(h)}
            ><RailIcon name="plus" /></button>
          </div>
          {#if sourcesOpen[h.hostKey]}
            {#if sourceForm?.hostKey === h.hostKey}
              {@render addSourceForm(h)}
            {/if}
            {#if h.sources.length === 0 && sourceForm?.hostKey !== h.hostKey}
              <p class="host-line indent">No sources. Add one to import ready tasks from {h.sourceKinds.map((k) => k.kind).join(', ')}.</p>
            {/if}
            <ul>
              {#each h.sources as src (src.id)}
                <li class="row srcrow" data-testid="backlog-source" data-id={src.id} data-kind={src.kind}>
                  <span class="tx">
                    <span class="l1"><span class="t">{sourceName(src)}</span><span class="badge">→ {src.projectName}</span></span>
                    <span class="m" class:err={!!src.status.lastError} data-testid="backlog-source-status">{sourceStatusText(src)} · {src.agent}</span>
                  </span>
                  <button type="button" class="icon" aria-label={`Remove the ${src.kind} source of ${src.projectName}`} title="Stop importing"
                    data-testid="backlog-source-remove" onclick={() => void removeSource(h, src)}><RailIcon name="x" /></button>
                </li>
              {/each}
            </ul>
          {/if}
        </div>
      {/if}
      {#if sections.length === 0}
        <p class="host-line">Nothing queued.</p>
      {/if}

      {#each sections as s (s.key)}
        <section class="project" aria-label={s.name} data-testid="backlog-project" data-project={s.project}>
          <div class="phead">
            <span class="tile" aria-hidden="true"><RailIcon name="folder" /></span>
            <span class="pname" title={s.project}>{s.name}</span>
            <span class="count">{s.running ? `${s.running} running · ` : ''}{s.queued} queued</span>
            <button
              type="button"
              class="icon"
              class:paused={s.paused}
              aria-pressed={s.paused}
              aria-label={s.paused ? `Resume ${s.name}` : `Pause ${s.name}`}
              title={s.paused ? `Resume ${s.name}` : `Pause ${s.name}: its items wait`}
              data-testid="backlog-pause-project"
              onclick={() => void togglePause(s.hostKey, s.paused, s.project, s.name)}
            ><RailIcon name={s.paused ? 'play' : 'pause'} /></button>
            <button
              type="button"
              class="icon"
              aria-label={`Add to ${s.name}`}
              title={`Add to ${s.name}`}
              data-testid="backlog-add-project"
              onclick={() => openForm(s.key, { hostKey: s.hostKey, project: s.project })}
            ><RailIcon name="plus" /></button>
          </div>
          {#if s.paused}<p class="host-line indent">paused</p>{/if}
          {#if form?.at === s.key}
            {@render addForm(false)}
          {/if}
          <ul>
            {#each s.items as item (item.id)}
              {@const ring = backlogActivityState(item)}
              {@const orb = backlogOrb(item)}
              {@const detail = backlogDetail(item)}
              {@const ask = backlogAsk(item)}
              {@const askAge = ask ? whyAge(item.why ?? undefined, humanClock.now) : undefined}
              {@const asks = item.state === 'running' && item.activity === 'needs-input'}
              {@const tries = attemptsText(item.attempts)}
              {@const badge = sourceBadge(item)}
              {@const editable = item.state === 'queued' || item.state === 'failed'}
              {@const up = item.state === 'queued' ? moveTarget(s.items, item.id, 'up') : null}
              {@const down = item.state === 'queued' ? moveTarget(s.items, item.id, 'down') : null}
              {@const key = rowKey(s.hostKey, item.id)}
              <!-- svelte-ignore a11y_no_noninteractive_tabindex, a11y_no_noninteractive_element_interactions
                   A list of focusable items (one roving stop), as the Inbox is. -->
              <li
                class="row"
                tabindex={key === stop ? 0 : -1}
                data-backlog-key={key}
                onkeydown={(e) => handleRowKeydown(e, key)}
                onfocusin={() => { stopKey = key; }}
                data-testid="backlog-item"
                data-id={item.id}
                data-state={item.state}
                aria-label={backlogItemLabel(item)}
              >
                {#if ring}<StateRing state={ring} announce={false} label={item.state === 'failed' ? (item.reason ?? 'Failed') : undefined} />{/if}
                <span class="lead">
                  {#if orb}
                    <StateOrb state={orb} flow={orb === 'working'} />
                  {:else}
                    <span class="chip" data-testid="backlog-queued-chip">queued</span>
                  {/if}
                </span>
                <span class="tx">
                  <span class="l1">
                    <span class="t" title={item.prompt}>{item.title}</span>
                    {#if badge}
                      {#if badge.url}
                        <a class="badge" href={badge.url} target="_blank" rel="noopener noreferrer" data-testid="backlog-source-badge"
                          title={`Open it in ${badge.kind}`}>{badge.text}</a>
                      {:else}
                        <span class="badge" data-testid="backlog-source-badge">{badge.text}</span>
                      {/if}
                    {/if}
                    {#if editable}
                      <select
                        class="prio"
                        data-p={item.priority}
                        aria-label={`Priority of ${item.title}`}
                        data-testid="backlog-priority"
                        disabled={busy[item.id]}
                        value={item.priority}
                        onchange={(e) => setPriority(s, item, (e.currentTarget as HTMLSelectElement).value as BacklogPriority)}
                      >
                        {#each BACKLOG_PRIORITIES as p (p)}<option value={p}>{PRIORITY_LABEL[p]}</option>{/each}
                      </select>
                    {:else}
                      <span class="prio" data-p={item.priority} data-testid="backlog-priority">{PRIORITY_LABEL[item.priority]}</span>
                    {/if}
                  </span>
                  <span class="m" class:err={item.state === 'failed'}>
                    {[item.agent, backlogStateWord(item), ask ? null : detail, worktreeText(item), tries, leaseText(item)].filter(Boolean).join(' · ')}
                  </span>
                  {#if ask}<span class="ask" data-testid="backlog-ask" title={ask}>{ask}{askAge ? ` · ${askAge}` : ''}</span>{/if}
                  <span class="acts">
                    {#if item.state === 'queued'}
                      <button type="button" class="icon" aria-label={`Move ${item.title} up`} title="Move up" data-testid="backlog-move-up"
                        disabled={!up || busy[item.id]} onclick={() => move(s, item, 'up')}><RailIcon name="up" /></button>
                      <button type="button" class="icon" aria-label={`Move ${item.title} down`} title="Move down" data-testid="backlog-move-down"
                        disabled={!down || busy[item.id]} onclick={() => move(s, item, 'down')}><RailIcon name="down" /></button>
                    {/if}
                    {#if canRetry(item)}
                      <button type="button" class="icon" aria-label={`Retry ${item.title}`} title="Queue it again" data-testid="backlog-retry"
                        disabled={busy[item.id]} onclick={() => retry(s, item)}><RailIcon name="retry" /></button>
                    {/if}
                    {#if hasTerminal(item)}
                      <button type="button" class="link" data-testid="backlog-open-terminal"
                        class:answer={asks}
                        title="Show its terminal" onclick={() => openTerminal(item)}><RailIcon name="open" /> {asks ? 'Open its terminal' : 'Terminal'}</button>
                    {/if}
                    <button type="button" class="icon" aria-label={`Remove ${item.title}`} title="Remove from the backlog" data-testid="backlog-remove"
                      disabled={busy[item.id] || item.state === 'starting'} onclick={() => remove(s, item)}><RailIcon name="x" /></button>
                  </span>
                </span>
              </li>
            {/each}
          </ul>
        </section>
      {/each}
    </section>
  {/each}
</div>

{#snippet addSourceForm(h: BacklogHost)}
  {#if sourceForm}
    <form class="add" data-testid="backlog-source-form" onsubmit={(e) => void submitSource(e, h)}>
      <ProjectPicker hosts={[{ key: h.hostKey, label: hostLabelOf(h.hostKey), reachable: true }]}
        projects={pickerProjects.filter((p) => p.hostKey === h.hostKey)}
        selected={{ hostKey: h.hostKey, project: sourceForm.project }}
        onselect={(c) => { if (sourceForm) sourceForm.project = c.project; }} />
      <div class="pair">
        <label>
          <span>From</span>
          <select data-testid="backlog-source-kind" value={sourceForm.kind}
            onchange={(e) => { if (sourceForm) { sourceForm.kind = (e.currentTarget as HTMLSelectElement).value; sourceForm.settings = {}; } }}>
            {#each h.sourceKinds as k (k.kind)}<option value={k.kind}>{k.kind}</option>{/each}
          </select>
        </label>
        <label>
          <span>Agent</span>
          <select data-testid="backlog-source-agent" value={sourceForm.agent}
            onchange={(e) => { const v = (e.currentTarget as HTMLSelectElement).value; if (sourceForm && (BACKLOG_AGENTS as readonly string[]).includes(v)) sourceForm.agent = v as BacklogAgent; }}>
            {#each BACKLOG_AGENTS as a (a)}<option value={a}>{a}</option>{/each}
          </select>
        </label>
      </div>
      {#each kindOf(h, sourceForm.kind)?.settings ?? [] as setting (setting.name)}
        <label>
          <span>{setting.name}{setting.required ? '' : ' (optional)'}</span>
          <input type="text" maxlength="512" data-testid={`backlog-source-setting-${setting.name}`} placeholder={setting.help}
            value={sourceForm.settings[setting.name] ?? ''}
            oninput={(e) => { if (sourceForm) sourceForm.settings = { ...sourceForm.settings, [setting.name]: (e.currentTarget as HTMLInputElement).value }; }} />
        </label>
      {/each}
      {#if sourceForm.error}<p class="error" role="alert">{sourceForm.error}</p>{/if}
      <div class="buttons">
        <button type="button" class="act" onclick={() => (sourceForm = null)}>Cancel</button>
        <button type="submit" class="act primary" data-testid="backlog-source-submit" disabled={sourceForm.busy}>{sourceForm.busy ? 'Adding…' : 'Add source'}</button>
      </div>
    </form>
  {/if}
{/snippet}

{#snippet addForm(choosePlace: boolean)}
  {#if form}
    <form class="add" data-testid="backlog-add-form" onsubmit={(e) => void submit(e)}>
      {#if choosePlace}
        <ProjectPicker hosts={pickerHosts(form.hostKey)} projects={pickerProjects} selected={{ hostKey: form.hostKey, project: form.project }}
          onselect={choosePlaceOf} />
      {/if}
      <label>
        <span>Prompt</span>
        <textarea data-testid="backlog-add-prompt" rows="4" maxlength={MAX_PROMPT_CHARS} bind:value={form.prompt}
          placeholder="What should the agent do?"></textarea>
      </label>
      <label>
        <span>Title (optional)</span>
        <input type="text" data-testid="backlog-add-title" maxlength={MAX_TITLE_CHARS} bind:value={form.title} placeholder="First line of the prompt" />
      </label>
      <div class="pair">
        <label>
          <span>Agent</span>
          <select data-testid="backlog-add-agent" value={form.agent} onchange={(e) => setFormAgent((e.currentTarget as HTMLSelectElement).value)}>
            {#each BACKLOG_AGENTS as a (a)}<option value={a}>{a}</option>{/each}
          </select>
        </label>
        <label>
          <span>Priority</span>
          <select data-testid="backlog-add-priority" value={form.priority} onchange={(e) => setFormPriority((e.currentTarget as HTMLSelectElement).value)}>
            {#each BACKLOG_PRIORITIES as p (p)}<option value={p}>{PRIORITY_LABEL[p]}</option>{/each}
          </select>
        </label>
      </div>
      {#if form.error}<p class="error" role="alert">{form.error}</p>{/if}
      <div class="buttons">
        <button type="button" class="act" onclick={() => (form = null)}>Cancel</button>
        <button type="submit" class="act primary" data-testid="backlog-add-submit" disabled={form.busy}>{form.busy ? 'Adding…' : 'Add'}</button>
      </div>
    </form>
  {/if}
{/snippet}

<style>
  .backlog {
    outline: none;
    display: flex;
    flex-direction: column;
    gap: 2px;
    padding-bottom: 8px;
    font-size: var(--fs-meta);
  }

  .top {
    display: flex;
    padding: 6px 10px 2px;
  }

  .sec {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 10px 10px 4px;
    font-weight: 600;
    color: var(--text-muted);
  }

  .sec .n {
    font-weight: 400;
    font-variant-numeric: tabular-nums;
  }

  .sec .line {
    flex: 1;
    height: 1px;
    background: var(--border);
  }

  .host-line {
    margin: 0;
    padding: 0 10px 4px;
    color: var(--text-muted);
  }

  .host-line.indent {
    padding-left: 30px;
  }

  .srchead {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 0 6px 2px 10px;
  }

  .srchead .toggle {
    margin-right: auto;
  }

  .chev {
    display: inline-grid;
    transition: transform 0.1s;
  }

  .chev.open {
    transform: rotate(90deg);
  }

  .badge {
    flex: none;
    padding: 0 5px;
    border: 1px solid var(--border);
    border-radius: 8px;
    color: var(--text-muted);
    font-size: 10px;
    line-height: 14px;
    white-space: nowrap;
    text-decoration: none;
  }

  a.badge:hover,
  a.badge:focus-visible {
    color: var(--text-primary);
    border-color: var(--accent, var(--text-muted));
  }

  .project {
    margin-top: 4px;
  }

  .phead {
    display: flex;
    align-items: center;
    gap: 6px;
    min-height: 24px;
    padding: 2px 6px 2px 10px;
    color: var(--text-primary);
  }

  .tile {
    flex: none;
    display: grid;
    place-items: center;
    width: 14px;
    color: var(--text-muted);
  }

  .pname {
    min-width: 0;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
    font-weight: 600;
  }

  .count {
    flex: none;
    margin-right: auto;
    color: var(--text-muted);
    font-variant-numeric: tabular-nums;
  }

  ul {
    list-style: none;
    margin: 0;
    padding: 0 6px 0 4px;
    display: flex;
    flex-direction: column;
    gap: 2px;
  }

  .row {
    position: relative;
    display: flex;
    align-items: flex-start;
    gap: 6px;
    padding: 4px 6px;
    border-radius: 4px;
  }

  .row:hover {
    background: var(--rail-hover);
  }

  .lead {
    flex: none;
    display: grid;
    place-items: center;
    min-width: 14px;
    height: 18px;
  }

  .chip {
    padding: 0 5px;
    border: 1px solid var(--border);
    border-radius: 8px;
    color: var(--text-muted);
    font-size: 10px;
    line-height: 14px;
  }

  .tx {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
    gap: 1px;
    line-height: 1.35;
    color: var(--text-primary);
  }

  .l1 {
    display: flex;
    align-items: baseline;
    gap: 6px;
    min-width: 0;
  }

  .t {
    flex: 0 1 auto;
    min-width: 0;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }

  .prio {
    flex: none;
    margin-left: auto;
    padding: 0 4px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--surface-overlay);
    color: var(--text-muted);
    font: inherit;
    font-size: 10px;
    line-height: 14px;
  }

  .prio[data-p='urgent'] { color: var(--st-error); border-color: currentColor; }
  .prio[data-p='high'] { color: var(--st-needs); }

  .m {
    color: var(--text-muted);
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }

  .m.err,
  .error {
    color: var(--tx-error);
  }

  .error {
    margin: 4px 10px;
  }

  /* What its agent asks, in the body text colour: the state word above it only says that it does. */
  .ask {
    display: -webkit-box;
    -webkit-line-clamp: 2;
    line-clamp: 2;
    -webkit-box-orient: vertical;
    overflow: hidden;
    color: var(--text-primary);
  }

  .acts {
    display: flex;
    align-items: center;
    gap: 2px;
  }

  .icon,
  .link,
  .toggle {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    padding: 1px 4px;
    border: 1px solid transparent;
    border-radius: 4px;
    background: none;
    color: var(--text-muted);
    font: inherit;
    cursor: pointer;
  }

  .toggle {
    border-color: var(--border);
    font-weight: 400;
  }

  /* The one thing this row wants done. */
  .link.answer {
    border-color: var(--border);
    color: var(--text-primary);
  }

  .icon:hover:not(:disabled),
  .link:hover,
  .toggle:hover {
    background: var(--surface-hover);
    color: var(--text-primary);
  }

  .icon:disabled {
    opacity: 0.35;
    cursor: default;
  }

  .toggle.paused,
  .icon.paused {
    color: var(--st-stalled);
  }

  .row:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }
  .icon:focus-visible,
  .link:focus-visible,
  .toggle:focus-visible,
  .act:focus-visible,
  .prio:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }

  .act {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    padding: 2px 10px;
    border-radius: 4px;
    border: 1px solid var(--border);
    background: var(--surface-overlay);
    color: var(--text-primary);
    font: inherit;
    cursor: pointer;
    white-space: nowrap;
  }

  .act:hover:not(:disabled) {
    background: var(--surface-hover);
  }

  .act:disabled {
    opacity: 0.5;
    cursor: default;
  }

  .act.primary {
    border-color: var(--accent-blue);
  }

  .add {
    display: flex;
    flex-direction: column;
    gap: 6px;
    margin: 4px 6px 6px 10px;
    padding: 8px;
    border: 1px solid var(--border);
    border-radius: 6px;
    background: var(--surface-raised);
  }

  .add label {
    display: flex;
    flex-direction: column;
    gap: 2px;
    color: var(--text-muted);
  }

  .add textarea,
  .add input,
  .add select {
    padding: 3px 6px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--bg-primary);
    color: var(--text-primary);
    font: inherit;
  }

  .add textarea {
    resize: vertical;
    min-height: 60px;
  }

  .pair {
    display: flex;
    gap: 8px;
  }

  .pair label {
    flex: 1;
  }

  .buttons {
    display: flex;
    justify-content: flex-end;
    gap: 6px;
  }

  .add .error {
    margin: 0;
    padding: 0;
  }

  .empty {
    padding: 24px 16px;
    text-align: center;
    color: var(--text-muted);
  }
</style>
