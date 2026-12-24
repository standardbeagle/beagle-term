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
  import { draftKeyOf, roundDrafts } from '$lib/stores/post-drafts';
  import { railClock } from '$lib/stores/rail.svelte';
  import { editRounds, type EditRoundHost } from '$lib/stores/edit-rounds.svelte';
  import RoundDiff from './RoundDiff.svelte';
  import {
    againstLabel, ARMING_MS, canSubmit, carryDrafts, collectRoundAnswers, defaultsText, expiresIn, initialDrafts, moveRank,
    roundFingerprint, toggleChoice, type PostRound, type QuestionDraft
  } from '$lib/utils/post-round';

  interface Props {
    post: Post;
    live?: boolean;
    overlays?: EditRoundHost;
    onError?: (message: string | null) => void;
  }

  let { post, live = true, overlays, onError = () => {} }: Props = $props();

  const round = $derived(post.round as PostRound);
  const takesAnswer = $derived(live && post.answerable && round.state === 'open');

  let drafts = $state<Record<string, QuestionDraft>>({});
  let draftsFor: PostRound | null = null;
  let fingerprint = '';
  let changed = $state(false);
  let armedAt = $state(0);
  let now = $state(Date.now());
  let sending = $state(false);

  $effect(() => {
    const fp = roundFingerprint(post.title, round);
    if (draftsFor?.id === round.id && fp === fingerprint) return;
    // A card opened again goes on from what was written on it, with Send disarmed as on any that appears.
    const kept = draftsFor?.id === round.id ? undefined : roundDrafts.get(draftKeyOf(post));
    if (kept?.round.id === round.id) {
      drafts = kept.drafts;
      draftsFor = kept.round;
      if (kept.fingerprint === fp) {
        changed = false;
        draftsFor = round;
        fingerprint = fp;
        armedAt = Date.now() + ARMING_MS;
        return;
      }
    }
    const sameRound = draftsFor?.id === round.id;
    drafts = sameRound ? carryDrafts(drafts, draftsFor, round) : initialDrafts(round);
    changed = sameRound;
    draftsFor = round;
    fingerprint = fp;
    // What the change took away stays away when the card is opened again.
    if (roundDrafts.get(draftKeyOf(post))) keep();
    armedAt = Date.now() + ARMING_MS;
  });

  // Apart from the effect above, which runs on every update of the post: one that changes nothing in the round (its
  // agent ended) must not take this timer with it, or Send stays disarmed for good.
  $effect(() => {
    const t = setTimeout(() => { now = Date.now(); }, Math.max(0, armedAt - Date.now()) + 20);
    return () => clearTimeout(t);
  });

  const armed = $derived(now >= armedAt);
  const left = $derived(expiresIn(round.expiresAt, Math.max(railClock.now, now)));
  const defaults = $derived(defaultsText(round));
  const program = $derived(round.app ?? 'the program');

  function keep() {
    roundDrafts.keep(draftKeyOf(post), { drafts: $state.snapshot(drafts) as Record<string, QuestionDraft>, round, fingerprint });
  }

  function set(id: string, d: QuestionDraft) {
    drafts = { ...drafts, [id]: d };
    keep();
    now = Date.now();
  }

  async function submit() {
    if (!armed || sending) return;
    sending = true;
    // Taken now: the card can be on another round by the time the answers are in.
    const answered = draftKeyOf(post);
    const refused = await posts.answer(post, { answers: collectRoundAnswers(round, drafts) });
    sending = false;
    if (!refused) roundDrafts.forget(answered);
    onError(refused);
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

  /** What the user answered, in labels, for a closed round. */
  function answered(qid: string): string | null {
    const a = post.answer?.values as Record<string, { choices?: string[]; text?: string | null }> | null | undefined;
    const q = round.questions.find((x) => x.id === qid);
    const got = a?.[qid];
    if (!q || !got) return null;
    const labels = (got.choices ?? []).map((c) => q.options.find((o) => o.id === c)?.label ?? c);
    return [labels.join(', '), got.text ?? ''].filter(Boolean).join(' — ');
  }
</script>

<section class="round" data-testid="post-round" data-round-id={round.id} data-protocol={round.protocol} data-round-state={round.state}>
  {#if round.app}
    <p class="claim" data-testid="post-round-claim" title="The program's own name for itself. The terminal above is what BeagleTerm verified.">
      Says it is <strong>{round.app}</strong>
    </p>
  {/if}
  {#if changed && takesAnswer}
    <p class="changed" data-testid="post-round-changed" role="status">{program} changed this question. Check it before you answer.</p>
  {/if}
  {#if left && takesAnswer}
    <p class="expiry" data-testid="post-round-expiry">
      If you do not answer within {left}, {program}{#if defaults} will use: <strong>{defaults}</strong>{:else} will stop waiting{/if}.
    </p>
  {/if}

  {#if round.protocol === 'question'}
    {#each round.questions as q (q.id)}
      {@const d = drafts[q.id] ?? { choices: [], text: '' }}
      <fieldset class="q" data-testid="post-round-question" data-question={q.id} data-kind={q.kind} disabled={!takesAnswer || sending}>
        {#if q.prompt}<legend class="prompt">{q.prompt}{#if !q.required}<span class="muted"> (optional)</span>{/if}</legend>{/if}
        {#if !takesAnswer && post.answer}
          <p class="answered" data-testid="post-round-answer">{answered(q.id) ?? 'Skipped'}</p>
        {:else if q.kind === 'choice' || q.kind === 'multi' || q.kind === 'confirm'}
          <div class="options" role={q.kind === 'multi' ? 'group' : 'radiogroup'}>
            {#each q.options as o (o.id)}
              {@const picked = d.choices.includes(o.id)}
              <button type="button" class="option" class:picked role={q.kind === 'multi' ? 'checkbox' : 'radio'}
                aria-checked={picked ? 'true' : 'false'} data-testid="post-round-option" data-option={o.id}
                onclick={() => set(q.id, toggleChoice(q, d, o.id))}>
                <span class="label">{o.label}{#if q.recommended.includes(o.id)}<span class="rec" title="The program's recommendation"> · recommended</span>{/if}</span>
                {#if o.detail}<span class="detail">{o.detail}</span>{/if}
              </button>
            {/each}
          </div>
          {#if q.kind === 'multi' && (q.min > 0 || q.max < q.options.length)}
            <p class="muted hint">{q.min === q.max ? `Choose ${q.min}` : `Choose ${q.min} to ${q.max}`}</p>
          {/if}
          {#if q.freeText}
            <textarea rows="2" maxlength="4000" placeholder={q.kind === 'choice' ? 'In your own words: instead of an option, or with it' : 'Anything to add (optional)'}
              data-testid="post-round-text" value={d.text}
              oninput={(e) => set(q.id, { choices: d.choices, text: e.currentTarget.value })}></textarea>
          {/if}
        {:else if q.kind === 'text'}
          {#if q.multiline}
            <textarea rows="4" maxlength="4000" data-testid="post-round-text" value={d.text}
              oninput={(e) => set(q.id, { choices: [], text: e.currentTarget.value })}></textarea>
          {:else}
            <input type="text" maxlength="4000" data-testid="post-round-text" value={d.text}
              oninput={(e) => set(q.id, { choices: [], text: e.currentTarget.value })} />
          {/if}
        {:else if q.kind === 'beagleterm.scale' && q.scale}
          <label class="scale">
            {#if q.scale.minLabel}<span class="muted">{q.scale.minLabel}</span>{/if}
            <input type="range" min={q.scale.min} max={q.scale.max} step={q.scale.step} data-testid="post-round-scale"
              value={d.text || String(q.scale.min)} oninput={(e) => set(q.id, { choices: [], text: e.currentTarget.value })} />
            {#if q.scale.maxLabel}<span class="muted">{q.scale.maxLabel}</span>{/if}
            <output>{d.text || '—'}</output>
          </label>
        {:else if q.kind === 'beagleterm.rank'}
          <ol class="rank" data-testid="post-round-rank">
            {#each d.choices as id, i (id)}
              <li>
                <span class="label">{q.options.find((o) => o.id === id)?.label ?? id}</span>
                <button type="button" class="link" aria-label="Move up" disabled={i === 0} onclick={() => set(q.id, moveRank(d, i, i - 1))}>↑</button>
                <button type="button" class="link" aria-label="Move down" disabled={i === d.choices.length - 1} onclick={() => set(q.id, moveRank(d, i, i + 1))}>↓</button>
              </li>
            {/each}
          </ol>
        {/if}
      </fieldset>
    {/each}
    {#if takesAnswer}
      <div class="acts">
        <button type="button" class="primary" data-testid="post-round-send" disabled={!armed || sending || !canSubmit(round, drafts)}
          onclick={() => void submit()}>Answer</button>
      </div>
    {/if}
  {:else}
    <p class="file" data-testid="post-round-path" title={round.path ?? ''}>
      <code>{round.path}</code>{#if round.line} · line {round.line}{/if}
    </p>
    {#if isDiff}
      <p class="muted against" data-testid="post-round-against">Compared with <code>{againstLabel(round)}</code></p>
    {/if}
    {#if isDiff && live && (takesAnswer || round.state === 'opened')}
      <div class="acts">
        <button type="button" class="primary" data-testid="post-round-open" disabled={takesAnswer && !armed} onclick={openDiff}>
          {takesAnswer ? 'Show diff' : 'Show diff again'}
        </button>
      </div>
    {:else if takesAnswer}
      <div class="acts">
        <button type="button" class="primary" data-testid="post-round-open" disabled={!armed} onclick={openFile}>
          {round.protocol === 'edit' ? 'Open in editor' : 'Open'}
        </button>
      </div>
      {#if round.protocol === 'edit'}
        <p class="muted hint">{program} waits until you close the editor. Saving writes the file; closing without saving cancels. If the file changes underneath you, you choose: overwrite it, reload it, or cancel the edit and keep your draft.</p>
      {/if}
    {/if}
  {/if}
  {#if round.state !== 'open'}
    <p class="ended muted" data-testid="post-round-ended">
      {#if round.state === 'withdrawn'}{program} withdrew this{#if round.withdrawReason}: {round.withdrawReason}{/if}.
      {:else if round.state === 'expired'}Expired before an answer{#if defaults}; {program} used its default{/if}.
      {:else if round.state === 'owner-gone'}{program} ended before an answer, so nobody hears one now.
      {:else}{round.state[0].toUpperCase() + round.state.slice(1)}.{/if}
    </p>
  {/if}
</section>

{#if diffOpen}
  <RoundDiff {post} onClose={() => { diffOpen = false; }} onOpenFile={openFromDiff} />
{/if}

<style>
  .round { display: flex; flex-direction: column; gap: 0.5rem; margin: 0.5rem 0; }
  .claim, .expiry, .changed, .hint, .ended { margin: 0; font-size: 0.85em; }
  .changed { color: var(--warning); }
  .q { border: none; padding: 0; margin: 0; display: flex; flex-direction: column; gap: 0.35rem; }
  .prompt { font-weight: 600; padding: 0; }
  .options { display: flex; flex-direction: column; gap: 0.25rem; }
  .option { text-align: left; display: flex; flex-direction: column; padding: 0.4rem 0.6rem; border: 1px solid var(--border); border-radius: 6px; background: transparent; color: inherit; cursor: pointer; }
  .option:hover:not(:disabled) { border-color: var(--accent); }
  .option.picked { border-color: var(--accent-blue); background: color-mix(in srgb, var(--accent-blue) 15%, transparent); }
  .detail, .muted, .rec { opacity: 0.75; font-size: 0.9em; }
  textarea, input[type='text'] {
    width: 100%; box-sizing: border-box; padding: 4px 6px; font: inherit; color: var(--fg-primary);
    background: var(--bg-secondary); border: 1px solid var(--border-color); border-radius: 3px;
  }
  .scale { display: flex; align-items: center; gap: 0.5rem; }
  .rank { margin: 0; padding-left: 1.25rem; }
  .rank li { display: flex; gap: 0.5rem; align-items: center; }
  .rank .label { flex: 1; }
  .file code, .against code { word-break: break-all; }
  .against { margin: 0; font-size: 0.85em; }
  .acts { display: flex; gap: 0.5rem; }
  .answered { margin: 0; }
</style>
