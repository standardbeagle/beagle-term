<script lang="ts">
  /**
   * Reviews, by project (Projects lens): every panel waiting on the user's answer, and each project's
   * archive of the ones that were answered, dismissed or withdrawn. The daemon decides all of it
   * (`reviews.svelte.ts`); this lists it. A pending row opens its panel; an archived one opens here,
   * read-only — what was asked and what was answered.
   */
  import When from '$lib/components/When.svelte';
  import { full } from '$lib/utils/formats.svelte';
  import { reviews } from '$lib/stores/reviews.svelte';
  import type { Surface } from '$lib/stores/surfaces.svelte';
  import { performInboxAct } from '$lib/utils/inbox-open';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { railClock } from '$lib/stores/rail.svelte';
  import { ago, answerLines, OUTCOME_LABEL, type ArchivedReview, type PendingReview } from '$lib/utils/review-list';
  import SurfaceCard from '$lib/components/surfaces/SurfaceCard.svelte';

  /** Archive rows shown per project before "Show all". */
  const ARCHIVE_PREVIEW = 5;

  let openArchives = $state<Set<string>>(new Set());
  let showAll = $state<Set<string>>(new Set());
  let error = $state<string | null>(null);

  const groups = $derived(reviews.groups);
  const viewing = $derived(reviews.viewing);

  function toggle(set: Set<string>, key: string): Set<string> {
    const next = new Set(set);
    if (next.has(key)) next.delete(key);
    else next.add(key);
    return next;
  }

  function openPending(p: PendingReview) {
    const pane = desktopStore.locateDaemonProcessPane(p.surface.ownerProcessId);
    performInboxAct({
      act: 'open-review',
      ref: pane ? { to: 'process', desktopId: pane.desktopId, processId: pane.processId } : null,
      ownerProcessId: p.surface.ownerProcessId,
      surfaceId: p.surface.id
    }, { say: (t) => (error = t) });
  }

  async function openArchived(a: ArchivedReview) {
    error = null;
    if (viewing?.archiveId === a.archiveId) {
      reviews.close();
      return;
    }
    error = await reviews.open(a);
  }

  /** The archived question as a card: closed, no actions, so it reads as it was and answers nothing. */
  function asSurface(a: ArchivedReview): Surface {
    return {
      id: a.id,
      ownerProcessId: a.ownerProcessId,
      emitter: { name: a.emitterName ?? undefined },
      kind: (a.kind as Surface['kind']) ?? 'markdown',
      title: a.title,
      placement: 'panel',
      data: a.data ?? {},
      actions: [],
      state: 'closed',
      seq: 0,
      sessionManagerId: a.sessionManagerId
    };
  }

  function when(iso: string): string {
    return full(Date.parse(iso)) || iso;
  }
</script>

{#if groups.length > 0}
  <div class="sec" aria-hidden="true"><span>Reviews</span><span class="line"></span></div>
  <div class="reviews" data-testid="reviews-section">
    {#each groups as g (g.key)}
      {@const archiveOpen = openArchives.has(g.key)}
      {@const shown = showAll.has(g.key) ? g.archived : g.archived.slice(0, ARCHIVE_PREVIEW)}
      <div class="group" data-testid="review-group" data-project={g.name}>
        <div class="group-head" title={g.path ?? g.name}>
          <span class="name">{g.name}</span>
          {#if g.pending.length}<span class="count" data-testid="review-pending-count">{g.pending.length} to review</span>{/if}
        </div>

        {#each g.pending as p (p.surface.sessionManagerId + p.surface.ownerProcessId + p.surface.id)}
          <button type="button" class="row pending" data-testid="review-pending" data-surface-id={p.surface.id}
            onclick={() => openPending(p)} title="Open the panel">
            <span class="orb" aria-hidden="true"></span>
            <span class="title">{p.surface.title ?? p.surface.id}</span>
            <span class="meta">{p.surface.emitter?.name ?? 'terminal'} · <When at={p.since}>{ago(p.since, railClock.now)}</When></span>
          </button>
        {/each}

        {#if g.archived.length}
          <button type="button" class="row fold" aria-expanded={archiveOpen} data-testid="review-archive-toggle"
            onclick={() => (openArchives = toggle(openArchives, g.key))}>
            <span class="chev" aria-hidden="true">{archiveOpen ? '▾' : '▸'}</span>
            <span class="title">Archive</span>
            <span class="meta">{g.archived.length}</span>
          </button>
          {#if archiveOpen}
            {#each shown as a (a.archiveId)}
              <button type="button" class="row archived" class:selected={viewing?.archiveId === a.archiveId}
                data-testid="review-archived" data-surface-id={a.id} data-outcome={a.outcome}
                aria-expanded={viewing?.archiveId === a.archiveId} onclick={() => void openArchived(a)}>
                <span class="badge" data-outcome={a.outcome}>{OUTCOME_LABEL[a.outcome]}</span>
                <span class="title">{a.title ?? a.id}</span>
                <span class="meta"><When at={a.closedAt}>{ago(a.closedAt, railClock.now)}</When>{#if !a.saved}{' '}· not saved{/if}</span>
              </button>
              {#if viewing?.archiveId === a.archiveId}
                {@const lines = answerLines(viewing)}
                <div class="viewer" data-testid="review-viewer">
                  <div class="facts">
                    Asked by {viewing.emitterName ?? 'a terminal'} · {when(viewing.askedAt)}<br />
                    {OUTCOME_LABEL[viewing.outcome]} · {when(viewing.closedAt)}
                  </div>
                  {#if viewing.data}
                    <SurfaceCard surface={asSurface(viewing)} readOnly />
                  {:else}
                    <div class="facts">Loading…</div>
                  {/if}
                  {#if lines.length}
                    <dl class="answer" data-testid="review-answer">
                      {#each lines as l, i (i)}
                        <dt>{l.label}</dt><dd>{l.value}</dd>
                      {/each}
                    </dl>
                  {:else if viewing.outcome !== 'submitted'}
                    <div class="facts">{viewing.outcome === 'dismissed' ? 'Closed without an answer.' : 'Withdrawn before it was answered.'}</div>
                  {/if}
                </div>
              {/if}
            {/each}
            {#if g.archived.length > ARCHIVE_PREVIEW && !showAll.has(g.key)}
              <button type="button" class="row more" onclick={() => (showAll = toggle(showAll, g.key))}>
                Show all {g.archived.length}
              </button>
            {/if}
          {/if}
        {/if}
      </div>
    {/each}
    {#if error}<div class="error" role="alert">{error}</div>{/if}
  </div>
{/if}

<style>
  .sec {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 10px 10px 4px;
    font-size: var(--fs-meta);
    font-weight: 600;
    color: var(--text-muted);
  }
  .sec .line {
    flex: 1;
    height: 1px;
    background: var(--border);
  }
  .reviews {
    display: flex;
    flex-direction: column;
    gap: 6px;
    padding: 0 6px;
  }
  .group {
    display: flex;
    flex-direction: column;
    gap: 1px;
  }
  .group-head {
    display: flex;
    align-items: baseline;
    gap: 6px;
    padding: 2px 4px;
    font-size: var(--fs-meta);
    font-weight: 600;
    color: var(--text-primary);
    min-width: 0;
  }
  .name {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .count {
    color: var(--accent-yellow);
    font-weight: 500;
  }
  .row {
    display: flex;
    align-items: center;
    gap: 6px;
    min-width: 0;
    width: 100%;
    padding: 3px 4px 3px 12px;
    border: none;
    border-radius: 4px;
    background: transparent;
    color: var(--text-primary);
    font: inherit;
    font-size: var(--fs-meta);
    text-align: left;
    cursor: pointer;
  }
  .row:hover,
  .row.selected {
    background: var(--bg-hover, rgba(127, 127, 127, 0.12));
  }
  .row:focus-visible {
    outline: 1px solid var(--accent-blue);
  }
  .title {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .meta {
    flex: 0 0 auto;
    color: var(--text-muted);
  }
  .orb {
    flex: 0 0 auto;
    width: 7px;
    height: 7px;
    border-radius: 50%;
    background: var(--accent-yellow);
  }
  .chev {
    flex: 0 0 auto;
    width: 10px;
    color: var(--text-muted);
  }
  .fold .title {
    color: var(--text-muted);
  }
  .badge {
    flex: 0 0 auto;
    padding: 0 4px;
    border-radius: 3px;
    font-size: 10px;
    border: 1px solid var(--border);
    color: var(--text-muted);
  }
  .badge[data-outcome='submitted'] {
    color: var(--accent-green);
    border-color: currentColor;
  }
  .more {
    color: var(--text-muted);
    padding-left: 22px;
  }
  .viewer {
    display: flex;
    flex-direction: column;
    gap: 6px;
    margin: 2px 0 6px 12px;
    padding: 6px;
    border-left: 2px solid var(--border);
  }
  .facts {
    font-size: 11px;
    color: var(--text-muted);
  }
  .answer {
    margin: 0;
    display: grid;
    grid-template-columns: auto 1fr;
    gap: 2px 8px;
    font-size: var(--fs-meta);
  }
  .answer dt {
    color: var(--text-muted);
  }
  .answer dd {
    margin: 0;
    white-space: pre-wrap;
    word-break: break-word;
  }
  .error {
    padding: 2px 4px;
    font-size: 11px;
    color: var(--accent-red);
  }
</style>
