<script lang="ts">
  /**
   * One surface (docs/features/surfaces.md): its header, its body by kind, and its actions.
   *
   * Nothing here runs on the emitter's say-so. An `event` action is sent back to it only when the
   * user presses it; an `open` action opens a web page through the app's own opener, or a file on the
   * emitter's host in the window's viewer (surface-open.ts); a `command`
   * action shows the exact line first and, when the user agrees, types it into the owner's
   * terminal WITHOUT pressing Enter — the user still decides whether it runs.
   */
  import { getContext, untrack, type Snippet } from 'svelte';
  import { surfaces, type Surface, type SurfaceAction } from '$lib/stores/surfaces.svelte';
  import { saysWhetherSent } from '$lib/stores/given-list.svelte';
  import { formAnswer, OWN_WORDS, OWN_WORDS_ALONE, takesOwnWords } from '$lib/utils/post-answer';
  import { markdownRenderer } from '$lib/utils/markdown-renderer.svelte';
  import { copyClickedCode } from '$lib/utils/markdown-actions';
  import { openPage } from '$lib/stores/browser-open';
  import { hostLinks, hostKeyOfRoute } from '$lib/stores/host-links.svelte';
  import type { OverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { OVERLAY_MANAGER_KEY } from '$lib/stores/overlay-manager-key';
  import { openSurfaceTarget, pickViewerOwner } from './surface-open';
  import { processStore } from '$lib/stores/process.svelte';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { terminalLabel } from '$lib/utils/terminal-label';
  import ActRow from '$lib/components/posts/ActRow.svelte';
  import SurfaceButtons from './SurfaceButtons.svelte';
  import SurfaceChart from './SurfaceChart.svelte';
  import { commandForm } from '$lib/stores/command-form.svelte';
  import PageReader from './PageReader.svelte';
  import { pages, parsePageRef, type PageProgress } from '$lib/stores/pages';
  import { tryRequest } from '$lib/stores/rpc';
  import { nativeAppFor, type SurfaceAppComponent } from './surface-apps';
  import { readRows, ROW_STATUSES, type RowStatus } from './surface-table';

  interface Props {
    surface: Surface;
    /** Pinned surfaces start collapsed to their first line. */
    compact?: boolean;
    /** An archived review: shown as it was asked, answering nothing (no close, no actions, no app). */
    readOnly?: boolean;
    /**
     * Drawn inside a container that supplies its own header and scrolling (the window's panel):
     * no header row, no border, and the body is not height-capped.
     */
    bare?: boolean;
    /**
     * The whole of a pane's tab, or of a panel of its own (PaneTabs, PanelHost): no header — the tab carries its
     * title, its state and its × — and the body, a page included, fills the box to its every edge.
     */
    fill?: boolean;
    /** The holder draws the card's buttons in a row of its own (`offered`, `press`), so none are drawn here. */
    ownRow?: boolean;
    /** Told the first heading of the page it shows. */
    onheading?: (heading: string | null) => void;
  }

  let { surface, compact = false, readOnly = false, bare = false, fill = false, ownRow = true, onheading }: Props = $props();
  // The viewer a path target opens in. Absent where no overlay manager is mounted (a unit test).
  const overlays = getContext<OverlayManager | undefined>(OVERLAY_MANAGER_KEY);
  // A pinned note starts collapsed to its first line; a page (a frame) can be folded to its header too, giving
  // the terminal under it the room.
  let expanded = $state(untrack(() => !compact));
  const collapsible = $derived(compact || (surface.kind === 'frame' && !readOnly));
  let root = $state<HTMLElement | null>(null);
  let busy = $state(false);
  let error = $state<string | null>(null);
  let proposed = $state<SurfaceAction | null>(null);
  let formValues = $state<Record<string, unknown>>({});

  $effect(() => {
    if (surface.kind === 'markdown' || surface.kind === 'form') void markdownRenderer.ensure();
  });

  // A frame surface the window draws itself (surface-apps.ts decides); its page is the fallback.
  const nativeApp = $derived(readOnly ? null : nativeAppFor(surface));
  /** An archived app round (an interview) is listed by its questions, not run again. */
  const askedQuestions = $derived(readOnly && surface.kind === 'frame' && Array.isArray(surface.data.questions)
    ? (surface.data.questions as Array<{ id?: string; title?: string; body?: string }>).filter((q) => typeof q?.title === 'string')
    : []);
  let Native = $state.raw<SurfaceAppComponent | null>(null);
  let nativeFailed = $state(false);
  $effect(() => {
    const app = nativeApp;
    if (!app) return;
    let live = true;
    app.load().then(
      (component) => { if (live) Native = component; },
      (cause: unknown) => {
        console.error('[surfaces] native renderer failed to load; showing the page', cause);
        if (live) nativeFailed = true;
      }
    );
    return () => { live = false; };
  });

  const closed = $derived(surface.state === 'closed');
  /** A page to read: the frame's own, or the report an interview is about. The page a native app sends for older windows is not one. */
  const drawnNative = $derived(!!nativeApp && !nativeFailed);
  const showsPage = $derived(surface.kind === 'frame' && !askedQuestions.length && (!drawnNative || surface.data.report === true));
  const pageHtml = $derived(typeof surface.data.html === 'string' ? surface.data.html : null);
  const pageRef = $derived(parsePageRef(surface.data.page));
  const loadPage = (onProgress: PageProgress) => pages.load(pageRef!, surface.sessionManagerId, tryRequest, onProgress);

  async function savePage(html: string, name: string) {
    const [{ saveToComputer }, { notificationStore }] = await Promise.all([import('$lib/utils/save-local'), import('$lib/stores/notifications.svelte')]);
    const where = await saveToComputer({ text: html, name });
    if (where) notificationStore.showToast('Saved to this computer', where, 'success');
  }
  /** The user answered it, and its emitter has not posted it again: it takes no second answer. */
  const answered = $derived(surface.review?.state === 'submitted');
  /** Pressed and sent from here: shown at once, and for good on a host whose server does not keep it. Until the surface is posted again. */
  let sent = $state<{ actionId: string; of: string } | null>(null);
  /** The press on its way. */
  let sending = $state<string | null>(null);
  let changing = $state(false);
  const version = $derived(surface.updatedAt ?? '');
  /** What it asks: the same page posted again is the same question. */
  const asked = $derived(JSON.stringify([surface.kind, surface.title, surface.data, surface.actions]));
  const chosen = $derived(surface.chosen?.actionId ?? (sent?.of === version && !surface.review ? sent.actionId : null));
  const chosenLabel = $derived(surface.actions.find((a) => a.id === chosen)?.label ?? chosen);
  /** Whom an answer goes to, called what the terminal lists call it and never by its whole command line. */
  const sentTo = $derived.by(() => {
    const name = surface.emitter?.name;
    const id = surface.emitter?.processId ?? surface.ownerProcessId;
    const named = processActivity.nameOf(id);
    if (!named || (name && name !== named.name && name !== named.commandLine)) return name || 'the terminal';
    return terminalLabel({ ...named, agent: processActivity.get(id)?.agent }).title;
  });
  /** The answer stands: its button is marked and the others are quiet, until the user says they change it. */
  const settled = $derived(chosen !== null && !changing);
  const actions = $derived(closed || readOnly ? []
    : surface.actions.filter((a) => !answered || chosen !== null || a.effect.type !== 'event'));
  /** The buttons to draw now: the one that sends only the user's words, once there are some. */
  const buttons = $derived(actions.filter((a) => a.id !== OWN_WORDS_ALONE || !takesOwnWords(surface) || String(formValues[OWN_WORDS] ?? '').trim()));
  const mark = $derived(sending ?? (settled ? chosen : null));
  // The daemon keeps it: what this card remembers would outlast it when the terminal asks again.
  $effect(() => {
    if (surface.chosen && sent) sent = null;
  });
  // There is nothing to change once the answer is gone (its terminal asks again).
  $effect(() => {
    if (chosen === null) changing = false;
  });
  $effect(() => {
    void asked;
    untrack(() => {
      changing = false;
      error = null;
    });
  });
  const md = $derived(typeof surface.data.markdown === 'string' ? surface.data.markdown : '');
  const html = $derived(markdownRenderer.renderSurface && md ? markdownRenderer.renderSurface(md) : null);
  const firstLine = $derived(md.split('\n').find((l) => l.trim())?.replace(/^#+\s*/, '') ?? '');

  // A table row is either a plain record of cells, or — what a published widget always sends — the
  // typed form {id?, status?, cells}. `tableRows` reads both into one shape.
  type Column = { key: string; label: string; align?: 'left' | 'right' | 'center' };
  const tableRows = $derived(readRows(surface.data.rows));
  const columns = $derived<Column[]>(
    Array.isArray(surface.data.columns)
      ? (surface.data.columns as Array<Column | string>).map((c) => (typeof c === 'string' ? { key: c, label: c } : c))
      : tableRows.length ? Object.keys(tableRows[0].cells).map((k) => ({ key: k, label: k })) : []
  );

  type Item = { id?: string; label?: string; detail?: string; badge?: string; status?: string };
  const items = $derived<Item[]>(Array.isArray(surface.data.items) ? (surface.data.items as Item[]).slice(0, 500) : []);
  const caption = $derived(typeof surface.data.caption === 'string' ? surface.data.caption : '');

  type Field = { name: string; label?: string; type?: string; options?: string[]; value?: unknown };
  const fields = $derived<Field[]>(
    Array.isArray(surface.data.fields) ? (surface.data.fields as Field[]).filter((f) => typeof f?.name === 'string') : []
  );
  // A re-post keeps what the user already typed; a field the emitter added starts at its value.
  $effect(() => {
    const declared = fields;
    untrack(() => {
      const next: Record<string, unknown> = {};
      for (const f of declared) next[f.name] = formValues[f.name] ?? f.value ?? (f.type === 'checkbox' ? false : '');
      formValues = next;
    });
  });

  const progress = $derived.by(() => {
    const value = Number(surface.data.value);
    const max = Number(surface.data.max ?? 100) || 100;
    return Number.isFinite(value) ? Math.max(0, Math.min(1, value / max)) : 0;
  });

  /**
   * A row's status, when it names one the window colours. Anything else draws as no status: the daemon
   * refuses an unknown one for a published widget, and an ordinary table never had one.
   */
  function statusOf(v: unknown): RowStatus | null {
    return typeof v === 'string' && (ROW_STATUSES as readonly string[]).includes(v) ? (v as RowStatus) : null;
  }

  function cell(v: unknown): string {
    if (v === null || v === undefined) return '';
    return typeof v === 'object' ? JSON.stringify(v) : String(v);
  }

  const sessionOnHost = () => hostLinks.managerOn(hostKeyOfRoute(surface.sessionManagerId) ?? '');

  const goThereLabel = $derived(surface.terminal ? `Go to ${processActivity.nameOf(surface.terminal.processId)?.name ?? surface.terminal.name}` : '');

  /** To the terminal it is about. Imported where it is used, as below: the card does not pull the desktop store in. */
  async function goThere() {
    if (!surface.terminal) return;
    try {
      const { goToTerminal } = await import('$lib/utils/post-owner');
      error = await goToTerminal(surface.terminal);
    } catch {
      error = 'The button could not be carried out.';
    }
  }

  export function offered(): SurfaceAction[] {
    return buttons;
  }

  /** The buttons of what the window draws itself, for the holder's row. */
  let nativeActs = $state.raw<Snippet | null>(null);
  export function appActs(): Snippet | null {
    return nativeActs;
  }

  export function pressing(): boolean {
    return busy;
  }

  /** The button that was pressed, on its way or answered with. */
  export function marked(): string | null {
    return mark;
  }

  export function isSettled(): boolean {
    return settled;
  }

  /** Changing the answer that was given: null where there is none to change. */
  export function change(): { on: boolean; toggle: () => void } | null {
    return chosen === null || answered || busy || !buttons.length ? null : { on: changing, toggle: () => (changing = !changing) };
  }

  export async function press(action: SurfaceAction): Promise<void> {
    if (closed || busy) return;
    error = null;
    if (action.effect.type === 'open') {
      busy = true;
      try {
        // Imported where it is used, as openCommandForm does: the card does not pull the desktop store in.
        const { desktopStore } = await import('$lib/stores/desktop.svelte');
        const host = hostKeyOfRoute(surface.sessionManagerId);
        error = await openSurfaceTarget(surface, action.effect.target, {
          openPage,
          viewerOwner: () => pickViewerOwner(
            desktopStore.desktops,
            [desktopStore.locateDaemonProcessPane(surface.ownerProcessId)?.desktopId, desktopStore.activeDesktopId],
            (sm) => host !== undefined && hostKeyOfRoute(sm) === host),
          activeDesktopId: () => desktopStore.activeDesktopId,
          setActiveDesktop: (id) => desktopStore.setActiveDesktop(id),
          openViewer: overlays
            ? (desktopId, path, ownerProcessId) =>
                overlays.openViewer(overlays.getOrCreateOverlay(desktopId), path, { ownerProcessId })
            : undefined
        });
      } catch {
        error = 'The button could not be carried out.';
      } finally {
        busy = false;
      }
      return;
    }
    if (action.effect.type === 'command') {
      proposed = action;
      return;
    }
    if (settled) return;
    const values = surface.kind === 'form' || (surface.kind === 'frame' && fields.length) ? formAnswer(surface, action.id, formValues) : undefined;
    const of = version;
    const question = asked;
    busy = true;
    sending = action.id;
    const refused = await surfaces.act(surface, action.id, values, changing ? { change: true } : undefined);
    busy = false;
    sending = null;
    if (!root?.isConnected) return;
    if (refused) {
      error = saysWhetherSent(refused)
        ? `${question === asked ? '' : 'About your answer to the page before this one: '}${refused}`
        : `${question === asked ? 'Not sent' : 'Your answer to the page before this one was not sent'} to ${sentTo}. ${refused}`;
      return;
    }
    if (question !== asked) return;
    error = null;
    changing = false;
    sent = { actionId: action.id, of };
  }

  /** An action the page raised itself; one of its buttons' is the answer, as if that was pressed. */
  async function raised(actionId: string, values: Record<string, unknown> | undefined): Promise<string | null> {
    if (surface.state === 'closed') return null;
    const change = changing && surface.actions.some((a) => a.id === actionId);
    const refused = await surfaces.act(surface, actionId, values, change ? { change: true } : undefined);
    if (change && !refused) changing = false;
    return refused;
  }

  function typeProposed() {
    const command = proposed?.effect.command;
    proposed = null;
    if (!command) return;
    processStore.sendInput(surface.ownerProcessId, command, surface.sessionManagerId);
  }

  async function dismiss() {
    error = await surfaces.dismiss(surface);
  }

  /** A `command` surface: the agent offers a command; the form runs in the PowerShell session the user is in. */
  async function openCommandForm(command: string | undefined, line: string | undefined) {
    const { desktopStore } = await import('$lib/stores/desktop.svelte');
    commandForm.open({ command, line, sessionManagerId: desktopStore.activeForegroundProcess?.sessionManagerId ?? sessionOnHost() ?? surface.sessionManagerId });
  }
</script>

{#snippet formFields()}
  <form class="fields" onsubmit={(e) => e.preventDefault()}>
    {#each fields as f (f.name)}
      <label>
        <span>{f.label ?? f.name}</span>
        {#if f.type === 'textarea'}
          <textarea rows="3" bind:value={formValues[f.name]} disabled={closed || answered || settled}></textarea>
        {:else if f.type === 'select'}
          <select bind:value={formValues[f.name]} disabled={closed || answered || settled}>
            {#each f.options ?? [] as o (o)}<option value={o}>{o}</option>{/each}
          </select>
        {:else if f.type === 'checkbox'}
          <input type="checkbox" bind:checked={formValues[f.name] as boolean} disabled={closed || answered || settled} />
        {:else if f.type === 'number'}
          <input type="number" bind:value={formValues[f.name]} disabled={closed || answered || settled} />
        {:else}
          <input type="text" bind:value={formValues[f.name]} disabled={closed || answered || settled} />
        {/if}
      </label>
    {/each}
  </form>
{/snippet}

<section class="surface" class:bare class:pane-fill={fill} data-kind={surface.kind} data-state={surface.state}
  data-testid={readOnly ? `archived-surface-${surface.id}` : `surface-${surface.id}`}
  data-session-manager-id={surface.sessionManagerId} aria-label={surface.title ?? surface.id} bind:this={root}>
  {#if !bare && !fill}
  <header>
    {#if collapsible}
      <button class="toggle" data-testid="surface-toggle" aria-expanded={expanded} onclick={() => (expanded = !expanded)}
        title={expanded ? 'Collapse' : 'Expand'}>{expanded ? '▾' : '▸'}</button>
    {/if}
    <span class="title">{surface.title || (compact && !expanded ? firstLine : '') || surface.id}</span>
    {#if surface.emitter?.name}<span class="emitter">{surface.emitter.name}</span>{/if}
    {#if surface.state === 'stale'}<span class="badge">stale</span>{/if}
    {#if closed && !readOnly}<span class="badge">ended</span>{/if}
    {#if !readOnly}
      <button class="close" onclick={dismiss} title="Dismiss" aria-label="Dismiss">{'×'}</button>
    {/if}
  </header>
  {/if}

  {#if expanded}
    <div class="body" class:app={drawnNative} class:page={showsPage && !drawnNative} class:with-report={showsPage && drawnNative}>
      {#if surface.kind === 'markdown' || (surface.kind === 'form' && md)}
        {#if html}
          <!-- Sanitized by renderSurfaceMarkdown: raw HTML escaped, forms, frames and images removed. -->
          <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
          <div class="md" onclick={(e) => void copyClickedCode(e)}>{@html html}</div>
        {:else}
          <pre class="plain">{md}</pre>
        {/if}
      {/if}

      {#if surface.kind === 'table'}
        <div class="table-wrap">
          <table>
            <thead><tr>{#each columns as c (c.key)}<th style:text-align={c.align}>{c.label}</th>{/each}</tr></thead>
            <tbody>
              <!-- Keyed by the row's own id when it has one: a republish moves and updates rows in place. -->
              {#each tableRows as row (row.key)}
                <tr data-status={row.status} data-row-id={row.id}>
                  {#each columns as c, ci (c.key)}
                    <td style:text-align={c.align} data-label={c.label}>
                      {#if ci === 0 && row.status}<span class="status-dot" role="img" title={row.status} aria-label={row.status}></span>{/if}
                      {cell(row.cells[c.key])}
                    </td>
                  {/each}
                </tr>
              {/each}
            </tbody>
          </table>
        </div>
        {#if caption}<div class="detail caption">{caption}</div>{/if}
      {:else if surface.kind === 'list'}
        <ul class="items">
          {#each items as item, i (item.id ?? i)}
            <li data-status={statusOf(item.status)}>
              {#if statusOf(item.status)}<span class="status-dot" role="img" title={item.status} aria-label={item.status}></span>{/if}
              <span class="label">{item.label ?? item.id}</span>
              {#if item.badge}<span class="badge">{item.badge}</span>{/if}
              {#if item.detail}<span class="detail">{item.detail}</span>{/if}
            </li>
          {/each}
        </ul>
        {#if caption}<div class="detail caption">{caption}</div>{/if}
      {:else if surface.kind === 'progress'}
        <div class="progress" role="progressbar" aria-valuemin={0} aria-valuemax={100}
          aria-valuenow={Math.round(progress * 100)}>
          <div class="fill" style:width="{progress * 100}%"></div>
        </div>
        {#if typeof surface.data.label === 'string'}<div class="detail">{surface.data.label}</div>{/if}
      {:else if surface.kind === 'form' && !readOnly}
        {@render formFields()}
      {:else if surface.kind === 'command'}
        {@const formCommand = typeof surface.data.command === 'string' ? surface.data.command : undefined}
        {@const formLine = typeof surface.data.line === 'string' ? surface.data.line : undefined}
        <div class="command-offer">
          <code>{formLine ?? formCommand}</code>
          {#if !readOnly}
            <button type="button" data-testid="surface-open-form" onclick={() => openCommandForm(formCommand, formLine)}>Open form</button>
          {/if}
        </div>
        {#if caption}<div class="detail caption">{caption}</div>{/if}
      {:else if surface.kind === 'chart'}
        <SurfaceChart data={surface.data} />
        {#if caption}<div class="detail caption">{caption}</div>{/if}
      {:else if surface.kind === 'frame'}
        {#if askedQuestions.length}
          <ol class="asked">
            {#each askedQuestions as q, i (q.id ?? i)}
              <li><span class="label">{q.title}</span>{#if q.body}<span class="detail">{q.body}</span>{/if}</li>
            {/each}
          </ol>
        {/if}
        {#if showsPage}
          <!-- An archived page, a closed one and a report answer nothing: they are there to read. -->
          <PageReader title={surface.title ?? surface.id} html={pageHtml} pageKey={pageRef?.hash ?? null} load={loadPage} data={surface.data}
            place={`${surface.ownerProcessId}/${surface.id}`} save={savePage}
            fill={!drawnNative && fill} {onheading}
            onaction={readOnly || closed || drawnNative ? undefined : raised} />
          {#if !drawnNative && !readOnly && fields.length}{@render formFields()}{/if}
        {/if}
        {#if drawnNative}
          {#if Native}
            <div class="native"><Native {surface} {bare} onacts={ownRow ? undefined : (given) => (nativeActs = given)} act={(_, id, values, opts) => surfaces.act(surface, id, values, opts)} /></div>
          {:else}
            <div class="loading">Loading…</div>
          {/if}
        {/if}
      {/if}
    </div>

    <div class="said">
      {#if proposed}
        <div class="proposed" role="alertdialog" aria-label="Type this command?">
          <span>Type into the terminal (you press Enter):</span>
          <code>{proposed.effect.command}</code>
          <button class="primary" onclick={typeProposed}>Type it</button>
          <button onclick={() => (proposed = null)}>Cancel</button>
        </div>
      {/if}

      {#if surface.terminal && !bare && !readOnly}
        <ActRow><button type="button" data-testid="surface-go-terminal" onclick={() => void goThere()}>{goThereLabel}</button></ActRow>
      {/if}
      {#if ownRow && buttons.length}
        <ActRow><SurfaceButtons card={{ offered, press, pressing, marked, isSettled, change }} /></ActRow>
      {/if}
      {#if buttons.length}
        <div class="told" role="status" data-testid="surface-told">
          {#if sending}Sending to {sentTo}&hellip;
          {:else if chosen !== null && changing}Pick the answer you want sent. {sentTo} was sent &ldquo;{chosenLabel}&rdquo;.
          {:else if chosen !== null}Sent to {sentTo}: &ldquo;{chosenLabel}&rdquo;.{/if}
        </div>
      {/if}
      {#if surface.keep && !readOnly && (answered || chosen !== null)}<div class="told" data-testid="surface-keep">Kept open: {surface.keep}</div>{/if}
      {#if error}<div class="error" role="alert">{error}</div>{/if}
    </div>
  {/if}
</section>

<style>
  .surface {
    display: flex;
    flex-direction: column;
    min-width: 0;
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    font-size: calc(12 * var(--px));
    color: var(--fg-primary);
  }
  .surface.bare {
    border: none;
    background: transparent;
  }
  .surface.bare .body,
  .surface.bare .body.app {
    max-height: none;
    overflow: visible;
    padding: 0;
  }
  /* What a pressed button says or asks: in view, wherever its page is scrolled to. */
  .surface.bare > .said {
    position: sticky;
    bottom: 0;
    z-index: 1;
    background: var(--surface-base);
  }
  .asked {
    margin: 0;
    padding: 4px 8px 4px 24px;
    display: flex;
    flex-direction: column;
    gap: 4px;
  }
  .asked li {
    display: flex;
    flex-direction: column;
  }
  .surface[data-state='stale'],
  .surface[data-state='closed'] {
    opacity: 0.75;
  }
  header {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 2px 6px;
    min-width: 0;
  }
  .title {
    flex: 1 1 auto;
    min-width: 0;
    font-weight: 600;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }
  .emitter,
  .detail {
    color: var(--fg-muted);
    font-family: var(--font-mono);
    font-size: calc(11 * var(--px));
  }
  .badge {
    padding: 0 4px;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-muted);
    font-size: calc(10 * var(--px));
  }
  button {
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 1px 8px;
    font-family: inherit;
    font-size: calc(11 * var(--px));
    cursor: pointer;
  }
  button:hover:not(:disabled) {
    background: var(--bg-hover);
  }
  button:focus-visible {
    outline: 1px solid var(--accent);
    outline-offset: 1px;
  }
  button.primary {
    border-color: var(--accent);
    background: var(--accent);
    color: var(--bg-primary);
  }
  button.danger {
    border-color: var(--accent-red, #d66);
    color: var(--accent-red, #d66);
  }
  .toggle,
  .close {
    border: none;
    background: none;
    padding: 0 4px;
    color: var(--fg-muted);
  }
  .body {
    padding: 4px 8px;
    max-height: 40vh;
    overflow: auto;
    overscroll-behavior: contain;
  }
  /* A page is as high as its content (SurfaceFrame): what holds the card scrolls it, never this body. */
  .body.page {
    max-height: none;
    overflow: visible;
  }
  /* An interview about a report: the report, and the questions beside it where there is room. */
  .body.with-report {
    display: grid;
    grid-template-columns: minmax(0, 1fr);
    gap: 10px;
  }
  .surface:has(> .with-report) {
    container-type: inline-size;
  }
  @container (min-width: 900px) {
    .body.with-report {
      grid-template-columns: minmax(0, 3fr) minmax(320px, 2fr);
      align-items: start;
    }
    /* The questions stay while the report beside them scrolls. */
    .surface.bare > .body.with-report > .native {
      position: sticky;
      top: 0;
    }
    :global([data-wide-page]) .body.with-report {
      grid-template-columns: minmax(0, 1fr);
    }
    :global([data-wide-page]) .surface.bare > .body.with-report > .native {
      position: static;
    }
  }
  .native {
    display: contents;
  }
  .with-report > .native {
    display: block;
    min-width: 0;
  }
  /* A pane's whole tab (fill): the card is the box, its body fills it, a page to every edge, scrolling inside. */
  .surface.pane-fill {
    flex: 1 1 auto;
    min-height: 0;
    border: none;
    border-radius: 0;
  }
  .surface.pane-fill > .body {
    flex: 1 1 auto;
    min-height: 0;
    max-height: none;
    overflow: auto;
  }
  .surface.pane-fill > .body.page,
  .surface.pane-fill > .body.app {
    display: flex;
    flex-direction: column;
    max-height: none;
    padding: 0;
    overflow: hidden;
  }
  /* A native app is a whole page's worth (an interview round): it gets the room its frame would. */
  .body.app {
    max-height: 70vh;
    padding: 6px 10px;
  }
  .loading {
    color: var(--fg-muted);
    padding: 6px 0;
  }
  /* A markdown surface is a document an agent wrote for the user to READ (a report, a plan), so it
     is set as one: a proportional face at a readable measure, whatever the UI font is; mono only
     for code. The app's reset zeroes every margin and padding, so lists, headings and cells get
     theirs back here. Tables and code wrap to the width there is: the panel scrolls
     down, and nothing in it scrolls sideways. */
  .md {
    font-family: var(--font-doc);
    font-size: max(13px, calc(var(--font-size, 14px) * 0.95));
    line-height: 1.55;
    padding: 2px 4px 6px;
    overflow-wrap: break-word;
  }
  .md > :global(*:first-child) {
    margin-top: 0;
  }
  .md :global(p),
  .md :global(ul),
  .md :global(ol),
  .md :global(blockquote),
  .md :global(h1),
  .md :global(h2),
  .md :global(h3),
  .md :global(h4),
  .md :global(h5),
  .md :global(h6) {
    max-width: 82ch;
  }
  .md :global(p) {
    margin: 0 0 0.75em;
  }
  .md :global(h1),
  .md :global(h2),
  .md :global(h3),
  .md :global(h4),
  .md :global(h5),
  .md :global(h6) {
    margin: 1.2em 0 0.45em;
    line-height: 1.25;
    font-weight: 650;
  }
  .md :global(h1) {
    font-size: 1.45em;
  }
  .md :global(h2) {
    font-size: 1.2em;
    padding-bottom: 0.2em;
    border-bottom: 1px solid var(--border-color);
  }
  .md :global(h3) {
    font-size: 1.05em;
  }
  .md :global(h4),
  .md :global(h5),
  .md :global(h6) {
    font-size: 1em;
    color: var(--fg-muted);
  }
  .md :global(ul),
  .md :global(ol) {
    margin: 0 0 0.75em;
    padding-left: 1.5em;
  }
  .md :global(ul) {
    list-style: disc;
  }
  .md :global(ol) {
    list-style: decimal;
  }
  .md :global(li) {
    margin: 0.2em 0;
  }
  .md :global(li > ul),
  .md :global(li > ol) {
    margin: 0.2em 0 0;
  }
  .md :global(li::marker) {
    color: var(--fg-muted);
  }
  .md :global(blockquote) {
    margin: 0 0 0.75em;
    padding: 0.1em 0 0.1em 0.9em;
    border-left: 3px solid var(--border-color);
    color: var(--fg-muted);
  }
  .md :global(hr) {
    margin: 1.2em 0;
    border: none;
    border-top: 1px solid var(--border-color);
  }
  .md :global(a) {
    color: var(--accent);
  }
  .md :global(code) {
    font-family: var(--font-mono);
    font-size: 0.9em;
    padding: 0.1em 0.35em;
    border-radius: 3px;
    background: var(--bg-secondary);
  }
  .md :global(pre) {
    margin: 0 0 0.75em;
    padding: 8px 10px;
    border-radius: 4px;
    background: var(--bg-secondary);
    white-space: pre-wrap;
    overflow-wrap: anywhere;
    line-height: 1.45;
  }
  .md :global(pre code) {
    padding: 0;
    background: none;
    font-size: 0.88em;
  }
  .md :global(.code-block) {
    margin: 0 0 0.75em;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    overflow: hidden;
  }
  .md :global(.code-block pre) {
    margin: 0;
    border-radius: 0;
  }
  .md :global(.code-toolbar) {
    display: flex;
    justify-content: flex-end;
    align-items: center;
    gap: 6px;
    padding: 2px 6px;
    background: var(--bg-tertiary, var(--bg-secondary));
    border-bottom: 1px solid var(--border-color);
  }
  .md :global(.code-lang) {
    margin-right: auto;
    color: var(--fg-muted);
    font-family: var(--font-mono);
    font-size: 0.8em;
  }
  .md :global(.code-btn) {
    font-size: 0.8em;
  }
  .md :global(.md-table) {
    max-width: 100%;
    margin: 0 0 1em;
  }
  .md :global(table) {
    border-collapse: collapse;
    font-size: 0.93em;
    line-height: 1.4;
  }
  .md :global(th),
  .md :global(td) {
    padding: 5px 10px;
    max-width: 48ch;
    overflow-wrap: anywhere;
    border: 1px solid var(--border-color);
    text-align: left;
    vertical-align: top;
    white-space: normal;
  }
  .md :global(th) {
    background: var(--bg-secondary);
    font-weight: 600;
  }
  .md :global(tbody tr:nth-child(even)) {
    background: color-mix(in srgb, var(--fg-primary) 4%, transparent);
  }
  .plain {
    margin: 0;
    white-space: pre-wrap;
    font-family: var(--font-mono);
  }
  /* A table that does not fit scrolls sideways by itself, and only a very long word breaks. */
  .table-wrap {
    min-width: 0;
    overflow: auto hidden;
  }
  table {
    border-collapse: collapse;
    font-family: var(--font-mono);
    font-size: calc(11 * var(--px));
  }
  th,
  td {
    padding: 2px 8px;
    border-bottom: 1px solid var(--border-color);
    text-align: left;
    vertical-align: top;
    max-width: 36ch;
    overflow-wrap: break-word;
  }
  th {
    color: var(--fg-muted);
    font-weight: 600;
  }
  /* A row or item's status (a published widget's rows): a dot in its first cell, and a tint for errors. */
  .status-dot {
    display: inline-block;
    width: 7px;
    height: 7px;
    margin-right: 6px;
    border-radius: 50%;
    vertical-align: middle;
    background: var(--fg-muted);
  }
  [data-status='ok'] .status-dot {
    background: var(--accent-green);
  }
  [data-status='info'] .status-dot {
    background: var(--accent-blue);
  }
  [data-status='warn'] .status-dot {
    background: var(--accent-yellow);
  }
  [data-status='error'] .status-dot {
    background: var(--accent-red);
  }
  tr[data-status='error'] td {
    color: var(--accent-red);
  }
  tr[data-status='muted'] td,
  li[data-status='muted'] {
    color: var(--fg-muted);
  }
  .caption {
    padding-top: 2px;
  }
  .items {
    margin: 0;
    padding: 0;
    list-style: none;
  }
  .items li {
    display: flex;
    gap: 8px;
    align-items: baseline;
    padding: 1px 0;
  }
  .progress {
    height: 6px;
    background: var(--bg-secondary);
    border-radius: 3px;
    overflow: hidden;
  }
  .fill {
    height: 100%;
    background: var(--accent);
  }
  .fields {
    display: flex;
    flex-direction: column;
    gap: 6px;
    /* The last field's focus ring stays clear of the buttons under it. */
    padding-bottom: 6px;
  }
  .fields label {
    display: flex;
    flex-direction: column;
    gap: 2px;
  }
  .fields input[type='text'],
  .fields input[type='number'],
  .fields textarea,
  .fields select {
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    font: inherit;
    padding: 2px 4px;
  }
  .told {
    padding: 0 14px 8px;
    color: var(--text-muted);
  }
  .told:empty {
    display: none;
  }
  .proposed {
    display: flex;
    flex-wrap: wrap;
    gap: 6px;
    align-items: center;
    padding: 4px 8px 6px;
  }
  .proposed code {
    font-family: var(--font-mono);
    background: var(--bg-secondary);
    padding: 1px 4px;
    border-radius: 3px;
  }
  .error {
    padding: 0 8px 4px;
    color: var(--accent-red, #d66);
    font-size: calc(11 * var(--px));
  }
  .command-offer { display: flex; gap: 8px; align-items: center; }
  .command-offer code { font-family: var(--font-mono, monospace); min-width: 0; overflow-wrap: anywhere; }
</style>
