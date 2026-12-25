<script lang="ts">
  /** A piece of work in full, beside the page it is on: what it waits for, how far it is, when it is likely done, and what belongs to it. */
  import { compareNames, count, full } from '$lib/utils/formats.svelte';
  import { emptyWords, onHost, waitsOn } from '$lib/utils/plan-overview';
  import { missingLinks, proofWords } from '$lib/utils/plan-project';
  import { ageText, finishWords, lateDetail, spanText, stageWords, stepMarks, type PlanAccount, type PlanOverview, type PlanPiece, type PlanProject } from '$lib/utils/project-plan';
  import { planShell } from '$lib/stores/plan-shell';
  import type { LinkProof } from '$lib/types/project-plan';
  import AttentionList from './AttentionList.svelte';
  import PlanDetail from './PlanDetail.svelte';
  import StageSquares from './StageSquares.svelte';
  import WhenDone from './WhenDone.svelte';

  interface Props { piece: PlanPiece; project: PlanProject; overview: PlanOverview; accounts?: PlanAccount[]; now: number; manyHosts?: boolean; onClose: () => void }
  let { piece, project, overview, accounts = [], now, manyHosts = false, onClose }: Props = $props();

  const STATES: Record<string, string> = { working: 'at work', 'needs-input': 'waits for you', idle: 'idle', stalled: 'gone quiet', ready: 'idle', unknown: '' };
  const waits = $derived(waitsOn(piece, project, overview));
  const said = $derived(stageWords(piece.stage, now));
  const done = $derived(finishWords(piece, now));
  const late = $derived(lateDetail(piece, now));
  const missing = $derived(missingLinks(piece, project));
  const started = $derived(piece.finish?.startedAt ?? null);
  /** Which account an agent uses is not known; where its host has only one of its kind, it is that one's limit that can stop it. */
  const risks = $derived([...new Set(piece.terminals.map((t) => t.agent).filter((a) => a !== null))].flatMap((agent) => {
    const own = accounts.filter((a) => a.provider === agent && piece.onHosts.some((h) => h.hostKey === a.hostKey));
    const words = own.length === 1 ? emptyWords(own[0], now) : null;
    return words ? [`${own[0].name}: ${words.charAt(0).toLowerCase()}${words.slice(1)}`] : [];
  }).sort(compareNames));

  const pageOf = (number: number) => (project.url && project.github.state !== 'not-github' ? `${project.url}/pull/${number}` : null);
  let refused = $state<string | null>(null);
  const go = async (what: Promise<string | null>) => { refused = await what; };
</script>

{#snippet proof(by: LinkProof)}<small>{proofWords(by)}</small>{/snippet}

<PlanDetail title={piece.title} {onClose}>
  <p class="project">{project.name}{manyHosts ? `, ${onHost(piece.onHosts.map((h) => h.hostLabel))}` : ''}</p>
  {#if waits.length > 0}<AttentionList items={waits} {now} forUser={waits.some((w) => overview.needsYou.includes(w))} />{/if}
  {#if refused}<p class="refused" role="alert">{refused}</p>{/if}

  <h4>How far it is</h4>
  <p data-tone={said.tone}><b>{said.text}</b></p>
  <div class="squares"><StageSquares stage={piece.stage} {now} words={false} /><span>{stepMarks(piece.stage).map((s) => s.words).join(', ')}</span></div>

  <h4>When it is done</h4>
  <WhenDone words={done} />
  {#if started !== null}<p class="quiet">Started <time datetime={new Date(started).toISOString()} title={full(started)}>{ageText(started, now)}</time></p>{/if}
  {#if late}
    <p data-tone={late.tone} data-testid="plan-late-detail">{late.text}.</p>
    {#each late.more as m (m)}<p class="quiet">{m}</p>{/each}
  {/if}
  {#each risks as r (r)}<p data-tone="trouble">{r}</p>{/each}

  <h4>What belongs to it</h4>
  <dl>
    {#each piece.terminals as t (t.processId)}
      <dt>Agent</dt>
      <dd>{[t.name, t.agent && t.agent !== t.name ? t.agent : null, STATES[t.state] ?? t.state].filter(Boolean).join(', ')}, for {spanText(now - t.startedAt)}
        <button type="button" class="plan-link" aria-label={`Open the terminal ${t.name}`} onclick={() => go(planShell.openTerminal(t.processId))}>Open the terminal</button>{@render proof(t.by)}</dd>
    {/each}
    {#each piece.earlier as e (`${e.processId} ${e.lastSeenAt}`)}
      <dt>Earlier</dt><dd>{e.name}, last on it {ageText(e.lastSeenAt, now)}{@render proof(e.by)}</dd>
    {/each}
    {#if piece.earlierTotal > piece.earlier.length}<dt>Earlier</dt><dd>{count(piece.earlierTotal - piece.earlier.length)} more</dd>{/if}
    {#if piece.branch}<dt>Branch</dt><dd class="mono">{piece.branch}</dd>{/if}
    {#each piece.pullRequests as pr (pr.number)}
      {@const url = pageOf(pr.number)}
      <dt>Pull request</dt>
      <dd>{#if url}<button type="button" class="plan-link" onclick={() => go(planShell.openWebPage(url))}>#{pr.number}</button>{:else}#{pr.number}{/if}{@render proof(pr.by)}</dd>
    {/each}
    {#if piece.mergedBefore}<dt>Merged before</dt><dd>#{piece.mergedBefore.number} {piece.mergedBefore.title}, {ageText(piece.mergedBefore.mergedAt, now)}{@render proof(piece.mergedBefore.by)}</dd>{/if}
    {#each piece.issues as i (i.number)}
      <dt>Issue</dt>
      <dd>{#if i.url}<button type="button" class="plan-link" onclick={() => go(planShell.openWebPage(i.url!))}>#{i.number} {i.title}</button>{:else}#{i.number} {i.title}{/if}{@render proof(i.by)}</dd>
    {/each}
    {#if piece.issuesMore}<dt>Issues</dt><dd>There are more</dd>{/if}
    {#each piece.tasks as t (t.id)}<dt>Task</dt><dd>{[t.title ?? t.id, t.status?.replace(/[-_]/g, ' ')].filter(Boolean).join(', ')}{@render proof(t.by)}</dd>{/each}
    {#each piece.backlog as b (b.id)}<dt>Backlog</dt><dd>{b.title}, {b.state.replace(/-/g, ' ')}{@render proof(b.by)}</dd>{/each}
    {#each piece.folders as f (f)}<dt>Folder</dt><dd class="mono">{f}</dd>{/each}
  </dl>
  {#if missing.length > 0}
    <h4>What it does not have</h4>
    <dl data-testid="plan-missing">{#each missing as m (m.name)}<dt>{m.name}</dt><dd class="none">{m.text}</dd>{/each}</dl>
  {/if}
</PlanDetail>

<style>
  .project { margin: 0 0 10px; font-weight: 700; overflow-wrap: anywhere; }
  h4 { margin: 16px 0 5px; padding-top: 10px; border-top: 1px solid var(--border); font-size: 1em; font-weight: 650; }
  p { margin: 0 0 4px; }
  .quiet { margin-top: 4px; font-size: 0.88em; color: var(--text-muted); }
  .refused { color: var(--tx-trouble); }
  .squares { display: flex; align-items: baseline; gap: 9px; font-size: 0.88em; color: var(--text-muted); }
  dl { display: grid; grid-template-columns: 7.6em minmax(0, 1fr); gap: 6px 10px; margin: 0; }
  dt { color: var(--text-muted); }
  dd { margin: 0; overflow-wrap: anywhere; }
  dd small { display: block; font-size: 0.86em; color: var(--text-muted); }
  .none { color: var(--text-muted); }
  .mono { font-family: var(--font-mono, monospace); font-size: 0.92em; }
</style>
