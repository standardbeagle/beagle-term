<script lang="ts">
  /**
   * A Program Question / Program Edit round inside a post card (docs/protocols/program-question.md, Presentation;
   * program-edit.md, The edit). The daemon decided what it is and whether it still takes an answer; this draws the
   * questions, keeps the user's draft, and sends what the user chose — nothing they did not: no option is
   * preselected, and the program's default is SHOWN beside the expiry, never applied.
   *
   * Attribution: the terminal that asked is verified (the card's header); the program's `app` is only its claim,
   * and is labelled as one. Send is disarmed for a moment whenever the round appears or changes, so a keypress meant
   * for something else cannot answer it, and a change in place says so.
   */
  import { posts, type Post } from '$lib/stores/posts.svelte';
  import { railClock } from '$lib/stores/rail.svelte';
  import { editRounds, type EditRoundHost } from '$lib/stores/edit-rounds.svelte';
  import RoundDiff from './RoundDiff.svelte';
  import RoundNotes from './RoundNotes.svelte';
  import RoundQuestions from './RoundQuestions.svelte';
  import { againstLabel, roundEnding, type PostRound } from '$lib/utils/post-round';
  import { createRoundAnswer } from '$lib/utils/round-answer.svelte';
  import type { ChatAttachments } from '$lib/stores/chat-attachments.svelte';

  interface Props {
    post: Post;
    live?: boolean;
    overlays?: EditRoundHost;
    onError?: (message: string | null) => void;
    /** False where the holder draws the card's one button (`main`) in its own row. */
    ownRow?: boolean;
    /** The files that go with the answer; the holder draws them. */
    files?: ChatAttachments | null;
  }

  let { post, live = true, overlays, onError = () => {}, ownRow = true, files = null }: Props = $props();

  const round = $derived(post.round as PostRound);
  const takesAnswer = $derived(live && post.answerable && round.state === 'open');

  const answer = createRoundAnswer(() => post, (p, answers) => posts.answer(p, { answers }), () => files);
  const ending = $derived(roundEnding(round));
  const program = $derived(round.app ?? 'the program');

  async function submit() {
    onError(await answer.submit());
  }

  function openFile() {
    onError(editRounds.open(post, overlays));
  }

  /** A diff offer opens here, over the window: both sides read now. The first open reports the offer opened. */
  let diffOpen = $state(false);
  const isDiff = $derived(round.protocol === 'offer' && round.view === 'diff');
  function openDiff() {
    diffOpen = true;
    if (takesAnswer) void posts.answer(post, { edit: { outcome: 'opened' } }).then((refused) => onError(refused));
  }
  /** The file itself, from the diff (the viewer at the offer's line), where the card has a desktop to open it on. */
  const openFromDiff = $derived(overlays ? () => onError(editRounds.view(post, overlays)) : undefined);

  const act = $derived.by(() => {
    if (round.protocol === 'question') return takesAnswer ? { label: 'Answer', testid: 'post-round-send', disabled: !answer.canSend, run: () => void submit() } : null;
    if (isDiff && live && (takesAnswer || round.state === 'opened')) {
      return { label: takesAnswer ? 'Show diff' : 'Show diff again', testid: 'post-round-open', disabled: takesAnswer && !answer.armed, run: openDiff };
    }
    return takesAnswer ? { label: round.protocol === 'edit' ? 'Open in editor' : 'Open', testid: 'post-round-open', disabled: !answer.armed, run: openFile } : null;
  });

  /** The one thing to press here now: what answers the round, or opens its file. */
  export function main() {
    return act;
  }
</script>

<section class="round" data-testid="post-round" data-round-id={round.id} data-protocol={round.protocol} data-round-state={round.state}>
  <RoundNotes {round} {takesAnswer} changed={answer.changed} now={Math.max(railClock.now, answer.now)} />

  {#if round.protocol === 'question'}
    <RoundQuestions {post} {answer} {takesAnswer} />
  {:else}
    <p class="file" data-testid="post-round-path" title={round.path ?? ''}>
      <code>{round.path}</code>{#if round.line}{' '}· line {round.line}{/if}
    </p>
    {#if isDiff}
      <p class="muted against" data-testid="post-round-against">Compared with <code>{againstLabel(round)}</code></p>
    {/if}
    {#if takesAnswer && round.protocol === 'edit'}
      <p class="muted hint">{program} waits until you close the editor. Saving writes the file; closing without saving cancels. If the file changes underneath you, you choose: overwrite it, reload it, or cancel the edit and keep your draft.</p>
    {/if}
  {/if}
  {#if ownRow && act}
    <div class="acts">
      <button type="button" class="primary" data-testid={act.testid} disabled={act.disabled} onclick={act.run}>{act.label}</button>
    </div>
  {/if}
  {#if ending}
    <p class="ended muted" data-testid="post-round-ended">{ending}</p>
  {/if}
</section>

{#if diffOpen}
  <RoundDiff {post} onClose={() => { diffOpen = false; }} onOpenFile={openFromDiff} />
{/if}

<style>
  .round { display: flex; flex-direction: column; gap: 0.5rem; margin: 0.5rem 0; }
  .hint, .ended { margin: 0; font-size: 0.85em; }
  .muted { opacity: 0.75; font-size: 0.9em; }
  .file code, .against code { word-break: break-all; }
  .against { margin: 0; font-size: 0.85em; }
  .acts { display: flex; gap: 0.5rem; }
  /* The question page's main button (InterviewSurface): every act of this card is its main one. */
  .acts button {
    border: 1px solid var(--accent);
    background: var(--accent);
    color: var(--bg-primary);
    border-radius: 4px;
    padding: 4px 12px;
    min-height: 32px;
    font: inherit;
    font-weight: 600;
    cursor: pointer;
    touch-action: manipulation;
  }
  .acts button:disabled { opacity: 0.5; cursor: default; }
</style>
