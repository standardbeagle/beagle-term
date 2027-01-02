<script lang="ts">
  /** A text a model wrote from proof, a press release or a summary: who wrote and read it, what is still wrong in it, and the text. */
  import { draftFile, draftWords, type ProofActs } from '$lib/utils/proof';
  import type { ProofDraft } from '$lib/types/proof';

  interface Props { draft: ProofDraft; name: string; acts: Pick<ProofActs, 'file' | 'write'>; mayWrite?: boolean }
  let { draft, name, acts, mayWrite = false }: Props = $props();

  let text = $state<string | null>(null);
  let said = $state<string | null>(null);
  let busy = $state(false);
  let turn = 0;
  // Another text took its place: the one on screen is not it any more.
  $effect(() => { void draft.writtenAt; return () => { turn++; text = null; }; });

  async function read() {
    const mine = ++turn;
    said = null;
    if (text !== null) { text = null; return; }
    const got = await acts.file(draftFile(draft), () => {}, () => mine === turn);
    if (mine !== turn) return;
    if ('error' in got) { said = got.error; return; }
    const whole = await got.blob.text();
    if (mine === turn) text = whole;
  }
  async function write() {
    busy = true;
    said = (await acts.write()).say;
    busy = false;
  }
</script>

<div class="draft" data-testid="proof-draft" data-stage={draft.stage}>
  <p><b>{name}</b> {draftWords(draft)}</p>
  {#if draft.remarks.length > 0 && draft.stage !== 'writing'}
    <p>Still to be checked:</p>
    <ul>{#each draft.remarks as remark (remark)}<li>{remark}</li>{/each}</ul>
  {/if}
  <div class="acts">
    {#if draft.writtenAt}<button type="button" class="act" aria-expanded={text !== null} data-testid="proof-draft-read" onclick={() => void read()}>{text === null ? 'Read the draft' : 'Close'}</button>{/if}
    {#if mayWrite && draft.stage !== 'writing'}<button type="button" class="act" disabled={busy} data-testid="proof-draft-write" onclick={() => void write()}>{draft.writtenAt ? 'Write it again' : 'Try again'}</button>{/if}
  </div>
  {#if text !== null}
    <p class="quiet">This is a draft. BeagleTerm sends it nowhere.</p>
    {#await import('$lib/components/rich/RichBody.svelte') then { default: RichBody }}<div class="text" data-testid="proof-draft-text"><RichBody markdown={text} remoteImages={false} /></div>{/await}
  {/if}
  {#if said}<p role="alert">{said}</p>{/if}
</div>

<style>
  .draft { display: grid; gap: 6px; min-width: 0; overflow-wrap: anywhere; }
  p { margin: 0; line-height: 1.45; }
  ul { margin: 0; padding-left: 1.2em; }
  .quiet { color: var(--text-muted); font-size: 0.9em; }
  .acts { display: flex; flex-wrap: wrap; gap: 6px; }
  .act { flex: none; padding: 5px 12px; border: 1px solid var(--border); border-radius: 6px; font: inherit; color: var(--text-primary); background: var(--bg-secondary); cursor: pointer; }
  .act:disabled { opacity: 0.55; cursor: default; }
  @media (pointer: coarse) { .act { min-height: 44px; } }
</style>
