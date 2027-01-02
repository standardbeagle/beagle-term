<script lang="ts">
  /**
   * What a finished task shows for itself (docs/features/proof.md): its video, presentation and reports, what is missing and why, and the
   * user's word on it. The same on the task, in the notice and on the phone; `acts` asks the host the way the place it is in does.
   */
  import { onDestroy, untrack } from 'svelte';
  import { formatBytes } from '$lib/utils/format-bytes';
  import { isEarlier, PROOF_ACT, PROOF_NAME, proofWords, type ProofActs } from '$lib/utils/proof';
  import type { Proof, ProofDraft, ProofPiece } from '$lib/types/proof';
  import DraftView from './DraftView.svelte';
  import type { OpenPageLink } from '$lib/components/surfaces/page-links';

  interface Props {
    proof: Proof;
    acts: ProofActs;
    /** The press release written from its facts. */
    draft?: ProofDraft | null;
    /** The user may have it written again from here. */
    mayWrite?: boolean;
    /** The user may accept it and send it back from here. */
    mayAnswer?: boolean;
    /** Sending it back starts its agent: a phone without "Start agents" may only accept. */
    maySendBack?: boolean;
    /** The phone: a page takes the whole screen. */
    wholeScreen?: boolean;
    openLink?: OpenPageLink;
  }
  let { proof, acts, draft = null, mayWrite = false, mayAnswer = true, maySendBack = mayAnswer, wholeScreen = false, openLink }: Props = $props();

  const MAX_COMMENT = 3000;
  const words = $derived(proofWords(proof));
  const waits = $derived(proof.stage === 'missing' || proof.stage === 'handedIn');
  const whyNot = (kind: string) => proof.reasons.find((r) => r.kind === kind)?.why;
  /** Said not to apply: not missing, and worth a line. */
  const skipped = $derived(proof.reasons.filter((r) => !proof.missing.includes(r.kind) && !proof.pieces.some((p) => p.kind === r.kind && !isEarlier(proof, p))));

  let open = $state.raw<{ piece: ProofPiece; url?: string; text?: string } | null>(null);
  let progress = $state(0);
  let failed = $state<string | null>(null);
  let turn = 0;

  function close() {
    turn++;
    if (open?.url) URL.revokeObjectURL(open.url);
    open = null;
    failed = null;
  }
  onDestroy(close);
  // Another file took its place: what is on screen is not what the user's word would be on.
  const replaced = $derived(open !== null && !proof.pieces.some((p) => p.file === open?.piece.file && !p.goneAt));
  $effect(() => { if (replaced) untrack(close); });

  async function show(piece: ProofPiece) {
    const again = open?.piece.file === piece.file && !failed;
    close();
    if (again) return;
    const mine = turn;
    progress = 0;
    open = { piece };
    const got = await acts.file(piece, (received, bytes) => { if (mine === turn) progress = received / bytes; }, () => mine === turn);
    if (mine !== turn) return;
    if ('error' in got) { failed = got.error; return; }
    if (piece.kind === 'video') { open = { piece, url: URL.createObjectURL(got.blob) }; return; }
    const text = await got.blob.text();
    if (mine === turn) open = { piece, text };
  }

  let busy = $state(false);
  let commenting = $state(false);
  let comment = $state('');
  let said = $state<string | null>(null);

  async function answer(how: (seen: string) => ReturnType<ProofActs['accept']>) {
    if (busy) return;
    busy = true;
    said = null;
    const { done, say } = await how(proof.changedAt);
    busy = false;
    said = say;
    // What was written stays when the host did not take it.
    if (done) { commenting = false; comment = ''; }
  }
</script>

{#if words}
  <section class="proof" data-testid="proof" data-item={proof.id} data-stage={proof.stage} aria-label="Proof of the work">
    <p class="stage" data-tone={proof.stage === 'missing' ? 'need' : undefined}>{words}</p>
    {#if proof.stage === 'sentBack' && proof.comment}<blockquote>{proof.comment}</blockquote>{/if}
    <ul>
      {#each proof.pieces as piece (piece.kind)}
        <li data-kind={piece.kind}>
          <div class="piece">
            <span><b>{piece.kind === 'press-release' ? 'Facts for the press release' : PROOF_NAME[piece.kind]}</b> {piece.shows}
              <small>{formatBytes(piece.bytes)}{piece.commit ? `, made at ${piece.commit.slice(0, 10)}` : ''}{piece.withheld > 0 ? `, ${piece.withheld} private ${piece.withheld === 1 ? 'name' : 'names'} taken out` : ''}{isEarlier(proof, piece) ? ', from an earlier agent' : ''}</small></span>
            {#if piece.goneAt}<small>Deleted by your rule for old videos</small>
            {:else}<button type="button" class="act" data-testid={`proof-open-${piece.kind}`} aria-expanded={open?.piece.kind === piece.kind}
              onclick={() => void show(piece)}>{open?.piece.kind === piece.kind ? 'Close' : PROOF_ACT[piece.kind]}</button>{/if}
          </div>
          {#if open?.piece.kind === piece.kind}
            {#if failed}<p role="alert">{failed}</p>
            {:else if open.url}
              <!-- svelte-ignore a11y_media_has_caption: its captions are part of the picture -->
              <video src={open.url} controls playsinline data-testid="proof-video" onerror={() => (failed = 'This video can\'t be played here.')}></video>
            {:else if open.text !== undefined && piece.kind === 'press-release'}
              {#await import('$lib/components/rich/RichBody.svelte') then { default: RichBody }}<div class="text"><RichBody markdown={open.text} remoteImages={false} /></div>{/await}
            {:else if open.text !== undefined}
              {#await import('$lib/components/surfaces/PageReader.svelte') then { default: PageReader }}
                <div class="page"><PageReader title={`${PROOF_NAME[piece.kind]}: ${proof.title}`} html={open.text} {openLink} onback={wholeScreen ? close : undefined} /></div>
              {/await}
            {:else}<p class="quiet" role="status">Loading, {Math.round(progress * 100)}%</p>{/if}
          {/if}
        </li>
      {/each}
      {#each proof.missing as kind (kind)}<li class="quiet" data-kind={kind} data-missing><b>No {PROOF_NAME[kind].toLowerCase()}</b> {whyNot(kind) ?? 'Its agent did not say why.'}</li>{/each}
      {#each skipped as r (r.kind)}<li class="quiet" data-kind={r.kind}><b>No {PROOF_NAME[r.kind].toLowerCase()}</b> {r.why}</li>{/each}
    </ul>
    {#if draft}<DraftView {draft} name="Press release" {acts} {mayWrite} />{/if}
    {#if mayAnswer && waits}
      {#if commenting}
        <label>What should be otherwise
          <textarea rows="3" maxlength={MAX_COMMENT} bind:value={comment} data-testid="proof-comment"></textarea></label>
        <div class="acts">
          <button type="button" class="act" data-testid="proof-send" disabled={busy || !comment.trim()} onclick={() => answer((seen) => acts.sendBack(seen, comment.trim()))}>{busy ? 'Sending…' : 'Send back'}</button>
          <button type="button" class="act" disabled={busy} onclick={() => (commenting = false)}>Cancel</button>
        </div>
      {:else}
        <div class="acts">
          <button type="button" class="act" data-testid="proof-accept" disabled={busy} onclick={() => answer(acts.accept)}>Accept</button>
          {#if maySendBack}<button type="button" class="act" data-testid="proof-send-back" disabled={busy} onclick={() => (commenting = true)}>Send back</button>{/if}
        </div>
        {#if !maySendBack}<p class="quiet">Sending it back starts its agent again. Allow "Start agents" for this phone in Settings on the computer.</p>{/if}
      {/if}
    {/if}
    {#if said}<p role="alert" data-testid="proof-said">{said}</p>{/if}
  </section>
{/if}

<style>
  .proof { display: grid; gap: 8px; margin: 10px 0; }
  p { margin: 0; line-height: 1.45; overflow-wrap: anywhere; }
  .stage { font-weight: 650; }
  ul { display: grid; gap: 8px; margin: 0; padding: 0; list-style: none; }
  li { display: grid; gap: 6px; min-width: 0; overflow-wrap: anywhere; }
  li.quiet { display: block; }
  .piece { display: flex; gap: 10px; align-items: start; justify-content: space-between; }
  .piece > span { min-width: 0; }
  small { display: block; }
  small, .quiet { color: var(--text-muted); font-size: 0.9em; }
  blockquote { margin: 0; padding-left: 10px; border-left: 2px solid var(--border); white-space: pre-wrap; overflow-wrap: anywhere; }
  video { width: 100%; max-height: 70vh; background: #000; }
  .page { min-height: 16em; }
  label { display: grid; gap: 4px; }
  textarea { width: 100%; box-sizing: border-box; font: inherit; color: inherit; background: var(--bg-primary); border: 1px solid var(--border); border-radius: 6px; padding: 6px 8px; }
  .acts { display: flex; flex-wrap: wrap; gap: 6px; }
  .act { flex: none; padding: 5px 12px; border: 1px solid var(--border); border-radius: 6px; font: inherit; color: var(--text-primary); background: var(--bg-secondary); cursor: pointer; }
  .act:disabled { opacity: 0.55; cursor: default; }
  @media (pointer: coarse) { .act { min-height: 44px; } }
</style>
