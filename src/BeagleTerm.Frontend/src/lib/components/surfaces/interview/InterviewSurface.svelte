<script lang="ts">
  /**
   * bctl's interview (`app: "beagle-interview/1"`), drawn natively in the window: the app's
   * theme, touch targets, and the shared SortableList for every ranking. It reads the same surface
   * data `interview.html` reads and answers with the same frame actions (`answer`, `end`, `revisit`,
   * `confirm`, `revise`, each with `round` and a fresh `sid`) through `act`, so bctl,
   * the daemon and the waiting agent cannot tell which one the user answered in. The page stays
   * the renderer for everything that is not this window (`surface-apps.ts` decides).
   *
   * Drafts live in `interviewState`, not here: a desktop switch destroys this component.
   */
  import { onMount, tick, untrack, type Snippet } from 'svelte';
  import { surfaceKey } from '$lib/utils/surface-key';
  import type { AppAct, AppSurface } from '../surface-apps';
  import { markdownRenderer } from '$lib/utils/markdown-renderer.svelte';
  import {
    answeredByHand, closingField, collectAnswers, hasRecommendation, logMarkdown, pressId, progress, progressText, readInterview, recordActivity, summaryEdits, useRecommendation
  } from './interview-model';
  import { aboutOf, interviewState } from './interview-state.svelte';
  import { sayLater } from '$lib/utils/say-later';
  import { attachMedia, needsMedia } from './interview-media';
  import InterviewQuestion from './InterviewQuestion.svelte';
  import InterviewMarkdown from './InterviewMarkdown.svelte';
  import OptionalMark from '$lib/components/OptionalMark.svelte';
  import QuestionFiles from '$lib/components/posts/QuestionFiles.svelte';
  import { createFileIntake } from '$lib/utils/file-intake.svelte';
  import type { ChatAttachments } from '$lib/stores/chat-attachments.svelte';

  interface Props {
    surface: AppSurface;
    /** How its answers are sent: through the window's surface store, or the phone's inbox. */
    act: AppAct;
    /**
     * Inside a container whose header already says the interview's title (a post card in
     * the panel): the title is not said twice, only the round.
     */
    bare?: boolean;
    /** The files that go with this round's answer: `act` sends them. Null where none can be attached. */
    files?: ChatAttachments | null;
    /** The files' button for a thumb. */
    touch?: boolean;
    /** The holder draws the buttons in a row of its own, outside what scrolls: it is given them, and null when they are gone. */
    onacts?: (acts: Snippet | null) => void;
  }

  let { surface, act, bare = false, files = null, touch = false, onacts }: Props = $props();

  const data = $derived(readInterview(surface.data));
  const key = $derived(surfaceKey(surface.sessionManagerId, surface.ownerProcessId, surface.id));

  // A state write, so before the template reads the session, never inside it.
  $effect.pre(() => {
    const k = key;
    const d = data;
    untrack(() => interviewState.prepare(k, d));
  });

  const session = $derived(interviewState.get(key));
  const busy = $derived(session?.sending === true);
  const uploading = $derived(session?.uploading === true);
  const closed = $derived(surface.state === 'closed');
  const waiting = $derived(!!session && session.sentRound === data.round && (data.status === 'asking' || data.status === 'summary'));
  const locked = $derived(closed || waiting || busy);
  /** A round that can still be answered takes files; its buttons wait until all of them are there. */
  const filesHere = $derived(!closed && !waiting && (data.status === 'asking' || data.status === 'summary') ? files : null);
  const filesWait = $derived(!!filesHere?.blocked);
  const intake = createFileIntake({
    takes: () => filesHere !== null && !busy,
    attach: (list, folders) => filesHere?.add(list, folders),
    offer: (list) => filesHere?.offer(list)
  });
  const counts = $derived(session ? progress(data.questions, session.drafts) : { answered: 0, preselected: 0, total: 0, complete: false, partial: false });
  /** The asker's own "Anything else?", drawn as the round's last field; without one the page has its own. */
  const closing = $derived(closingField(data.questions));
  const cards = $derived(closing ? data.questions.slice(0, -1) : data.questions);
  const anyRecommendation = $derived(data.questions.some(hasRecommendation));

  const about = $derived(aboutOf(key, data));
  const error = $derived(session?.refused?.about === about ? session.refused.text : null);
  /** Beside the button that was refused, where it is seen however far the questions are scrolled. */
  const errorInRow = $derived(data.status === 'asking' || data.status === 'summary');
  let copied = $state<string | null>(null);
  let copyBox = $state<string | null>(null);
  let copyTimer: ReturnType<typeof setTimeout> | null = null;
  let destroyed = false;

  /**
   * Everything about this answer is taken at the press: by the time anything comes back the panel may have moved on to
   * another interview, and then this component's props (and what is derived from them) are that one's.
   */
  async function send(actionId: string, values: Record<string, unknown>): Promise<void> {
    if (filesWait) return;
    const ticket = interviewState.beginSend(key);
    if (!ticket) return;
    const sent = ticket.session;
    const round = data.round;
    const title = data.title || 'Questions';
    const questions = data.questions;
    // As the user saw it: the agent may replace it while a drawing is still going up.
    const asked = surface;
    const press = act;
    function refuse(text: string) {
      ticket!.refused(text);
      if (destroyed) void sayLater(title, text);
    }
    try {
      // A sketch's drawing and recording go up first, as `upload` actions; the answer then names them.
      const answers = values.answers as Record<string, Record<string, unknown>> | undefined;
      if (answers && needsMedia(questions, sent.drafts)) {
        sent.uploading = true;
        const failed = await attachMedia(questions, sent.drafts, answers, round,
          // A part of the answer: delivered, but it is not the answer (the daemon files nothing yet).
          (id, v) => press(asked, id, v, { partial: true }));
        sent.uploading = false;
        if (failed) return refuse(failed);
      }
      const refusal = await press(asked, actionId, { round, sid: pressId(), ...values });
      if (refusal) return refuse(refusal);
      ticket.accepted();
    } finally {
      ticket.over();
    }
  }

  /** The round's last field, sent with the answers or alone: bctl hands it to the agent as `note`. */
  const roundNote = $derived(session?.roundNote.trim() ?? '');
  /** Written in the last field and nowhere else: there is something to send, but no question it answers. */
  const onlyWords = $derived(
    !counts.complete && !!(closing ? session?.drafts[closing.id]?.text?.trim() : roundNote)
      && !cards.some((q) => answeredByHand(q, session?.drafts[q.id] ?? {})));
  /** Only files so far: they can go alone too. */
  const onlyFiles = $derived(!counts.complete && !counts.partial && !onlyWords && !!filesHere?.items.length);
  const ownWords = () => (roundNote ? { note: roundNote } : {});

  function writeClosing(text: string) {
    if (!session || !closing) return;
    recordActivity(session.timing, closing.id, Date.now());
    session.drafts[closing.id] = { ...session.drafts[closing.id], text, touched: true };
  }

  function submit(partial = false) {
    if (!session || locked || data.status !== 'asking') return;
    if (!partial && !counts.complete) return;
    void send('answer', { answers: collectAnswers(data.questions, session.drafts, session.timing, partial), ...ownWords() });
  }

  function end() {
    // Whatever was typed so far goes too: ending is "enough questions", not "forget what I said".
    if (!session || locked) return;
    void send('end', { answers: collectAnswers(data.questions, session.drafts, session.timing), ...ownWords() });
  }

  function acceptAll() {
    if (!session || locked) return;
    for (const q of data.questions) if (hasRecommendation(q)) useRecommendation(q, session.drafts[q.id]);
  }

  function summaryAct(kind: 'confirm' | 'revise') {
    if (!session || locked) return;
    const values: Record<string, unknown> = { edits: summaryEdits(data.summary?.items ?? [], session.summary) };
    if (session.summaryNote.trim()) values.note = session.summaryNote.trim();
    void send(kind, values);
  }

  async function copyLog() {
    const text = logMarkdown(data.title, data.history);
    try {
      await navigator.clipboard.writeText(text);
      copyBox = null;
      copied = 'Copied';
      if (copyTimer) clearTimeout(copyTimer);
      copyTimer = setTimeout(() => { if (!destroyed) copied = null; }, 1500);
    } catch {
      copyBox = text; // No clipboard access: show it to copy by hand.
    }
  }

  function keydown(e: KeyboardEvent) {
    if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') {
      e.preventDefault();
      if (data.status === 'asking') submit();
    }
  }

  /**
   * The footer stays at the bottom of whatever scrolls the interview. Its height (it wraps in a narrow place) is told
   * to the controls above it, so one that is scrolled to by Tab, or by the page, stops above the footer, not behind it.
   * The holder's row is below what scrolls and hides nothing, but as it grows it takes the room from there all the same.
   */
  let ivEl = $state<HTMLElement>();
  let mainAct = $state<HTMLElement>();
  const footerEl = $derived(mainAct?.parentElement ?? null);
  let footerHeight = $state(0);
  $effect(() => {
    const el = footerEl;
    if (!el || typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(() => {
      const grew = el.offsetHeight > footerHeight;
      footerHeight = el.offsetHeight;
      // The first word typed can bring a button and with it a second row: over the field it is typed in.
      const typedIn = document.activeElement;
      if (grew && typedIn?.matches('input, textarea') && ivEl?.contains(typedIn) && !el.contains(typedIn))
        void tick().then(() => typedIn.scrollIntoView?.({ block: 'nearest' }));
    });
    observer.observe(el);
    return () => observer.disconnect();
  });

  $effect(() => {
    const give = onacts;
    if (!give) return;
    untrack(() => give(acts));
    return () => give(null);
  });
  // Ctrl+Enter sends from these buttons too, and in the holder's row they are not inside the interview.
  $effect(() => {
    const row = footerEl;
    if (!onacts || !row) return;
    // Not from the holder's own buttons there: Dismiss sends nothing.
    const key = (e: KeyboardEvent) => { if ((e.target as Element).closest('[data-interview-act]')) keydown(e); };
    row.addEventListener('keydown', key);
    return () => row.removeEventListener('keydown', key);
  });

  /**
   * Focus alone brings a text area's first line into view, not the area, and leaves what is already half in view where it
   * is. Not for a press with a pointer: what is pressed must not move away between down and up. (`:focus-visible` cannot
   * tell: a text field has it either way.) Any key in the window ends the press: Tab can come in from outside.
   */
  let pressed = false;
  function showWhole(e: FocusEvent) {
    const el = e.target as HTMLElement;
    if (!pressed && !footerEl?.contains(el)) el.scrollIntoView?.({ block: 'nearest' });
  }

  onMount(() => {
    void markdownRenderer.ensure();
    return () => {
      destroyed = true;
      if (copyTimer) clearTimeout(copyTimer);
    };
  });
</script>

<svelte:window onkeydowncapture={() => (pressed = false)} />

<!-- In the holder's row the buttons have the holder's look, and its height is the holder's to keep clear. -->
{#snippet acts()}
  {#if data.status === 'asking'}
    <button type="button" data-interview-act class="primary" class:btn={!onacts} disabled={locked || filesWait || !counts.complete} onclick={() => submit()} bind:this={mainAct}>Send answers</button>
    {#if counts.partial || onlyWords || onlyFiles}
      <button type="button" data-interview-act class:btn={!onacts} disabled={locked || filesWait} title="The questions still open go back as skipped, to be asked later"
        onclick={() => submit(true)}>{onlyFiles ? 'Send only my files' : onlyWords ? 'Send only my words' : "Send what I've answered"}</button>
    {/if}
    {#if anyRecommendation}
      <button type="button" data-interview-act class:btn={!onacts} disabled={locked} onclick={acceptAll}>Accept all recommendations</button>
    {/if}
    <span class="hint count" class:held={!!onacts} data-testid="interview-count">{progressText(counts)}</span>
    {#if !onacts}<span class="spacer"></span>{/if}
    {#if copied}<span class="hint">{copied}</span>{/if}
    <span class="hint keys" class:held={!!onacts} class:if-room={!!onacts}>Ctrl+Enter sends · 1–9 picks</span>
    <button type="button" data-interview-act class:btn={!onacts} disabled={locked || filesWait} onclick={end}>End interview</button>
  {:else if data.status === 'summary'}
    <button type="button" data-interview-act class="primary" class:btn={!onacts} disabled={locked || filesWait} onclick={() => summaryAct('confirm')} bind:this={mainAct}>Looks right</button>
    <button type="button" data-interview-act class:btn={!onacts} disabled={locked || filesWait} onclick={() => summaryAct('revise')}>Needs changes</button>
    <span class="spacer" class:held={!!onacts}></span>
    {#if copied}<span class="hint">{copied}</span>{/if}
    <span class="hint keys" class:held={!!onacts}>Edit any line: Looks right confirms with your edits</span>
  {/if}
  {#if error && errorInRow}<div class="error held" role="alert">{error}</div>{/if}
{/snippet}

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="iv" data-testid="interview" data-status={data.status} data-round={data.round} style:--iv-footer={onacts ? '0px' : `${footerHeight}px`}
  onkeydown={keydown} onfocusin={showWhole} bind:this={ivEl}
  onpointerdowncapture={() => (pressed = true)} {...intake.on}>
  <header>
    {#if !bare}<h3>{data.title || 'Questions'}</h3>{/if}
    {#if data.round}
      <span class="round">{data.status === 'summary' ? 'Summary' : data.status === 'done' ? 'Finished' : `Round ${data.round}`}</span>
    {/if}
  </header>
  {#if data.intro && data.status !== 'done'}<InterviewMarkdown text={data.intro} class="intro" />{/if}

  {#if data.status === 'thinking' || waiting}
    <div class="banner" role="status"><span class="dots">{waiting ? 'Sent. Waiting for the agent' : data.statusText || 'The agent is working on your answers'}</span></div>
  {:else if uploading}
    <div class="banner" role="status"><span class="dots">Sending your sketch and recording</span></div>
  {/if}
  {#if data.status === 'done'}
    <div class="banner" role="status"><InterviewMarkdown text={data.doneText || 'Finished. Continuing in the terminal.'} /></div>
  {/if}

  {#if session && data.status === 'asking'}
    <div class="questions">
      {#each cards as q, i (q.id)}
        {#if session.drafts[q.id]}
          <InterviewQuestion question={q} bind:draft={session.drafts[q.id]} timing={session.timing} n={i + 1} {locked} />
        {/if}
      {/each}
      <label class="own-words">
        <span class="last">{closing?.title ?? 'Anything else, in your own words'} <OptionalMark /></span>
        {#if closing}
          <textarea rows="2" maxlength="4000" data-testid="interview-own-words" data-question={closing.id} disabled={locked}
            placeholder={closing.placeholder ?? ''} value={session.drafts[closing.id]?.text ?? ''}
            oninput={(e) => writeClosing(e.currentTarget.value)}></textarea>
        {:else}
          <textarea rows="2" maxlength="4000" data-testid="interview-own-words" disabled={locked} value={session.roundNote}
            oninput={(e) => (session.roundNote = e.currentTarget.value)}></textarea>
        {/if}
      </label>
    </div>
  {:else if session && data.status === 'summary' && data.summary}
    {#if data.summary.markdown}<InterviewMarkdown text={data.summary.markdown} class="summary-md" />{/if}
    {#each data.summary.items as it (it.id)}
      {@const value = session.summary[it.id] ?? it.text}
      <div class="item" class:changed={value.trim() !== it.text}>
        <textarea rows="1" aria-label="Summary line" disabled={locked} {value}
          oninput={(e) => (session.summary[it.id] = e.currentTarget.value)}></textarea>
        {#if it.provenance}<span class="pill" title="Where this came from">{it.provenance}</span>{/if}
      </div>
    {/each}
    <textarea rows="2" class="note" placeholder="Anything to add or change? (optional)" aria-label="Anything to add or change"
      disabled={locked} value={session.summaryNote} oninput={(e) => (session.summaryNote = e.currentTarget.value)}></textarea>
  {/if}

  {#if session && filesHere}
    <QuestionFiles files={filesHere} disabled={locked} dropping={intake.dropping} {touch} />
  {/if}

  {#if data.history.length}
    {@const canRevisit = data.status === 'asking' && !locked && !filesWait}
    <details class="log" open={data.status === 'done' || data.status === 'summary'}>
      <summary>Decisions so far ({data.history.length})</summary>
      <ol>
        {#each data.history as e, i (`${e.id}-${i}`)}
          <li>
            <span>{e.title} —{' '}</span><span class="a">{e.answer || '—'}</span>
            {#if e.accepted}<span class="n">{' '}(recommended)</span>{/if}
            {#if canRevisit}<button type="button" class="link" onclick={() => void send('revisit', { question: e.id })}>revisit</button>{/if}
            {#if e.note}<div class="n">{e.note}</div>{/if}
          </li>
        {/each}
      </ol>
      <button type="button" class="link" onclick={copyLog}>Copy as Markdown</button>
      {#if copyBox !== null}<textarea class="copybox" readonly aria-label="Decision log" onfocus={(e) => e.currentTarget.select()}>{copyBox}</textarea>{/if}
    </details>
  {/if}

  {#if !onacts && (data.status === 'asking' || data.status === 'summary')}
    <footer>{@render acts()}</footer>
  {/if}
  {#if error && !errorInRow}<div class="error" role="alert">{error}</div>{/if}
</div>

<style>
  .iv {
    display: flex;
    flex-direction: column;
    gap: 8px;
    color: var(--fg-primary);
  }
  .iv :global(:is(button, input, textarea, select, a, summary, [tabindex])) {
    scroll-margin-bottom: calc(var(--iv-footer) + 14px); /* the 10 px strip under the footer (::after), and 4 of air */
  }
  header {
    display: flex;
    align-items: baseline;
    gap: 8px;
  }
  h3 {
    margin: 0;
    font-size: 1.1em;
    flex: 1;
    min-width: 0;
  }
  .round {
    color: var(--fg-muted);
    font-size: calc(11 * var(--px));
  }
  .iv :global(.intro) {
    color: var(--fg-muted);
  }
  .questions {
    display: flex;
    flex-direction: column;
    gap: 8px;
  }
  .banner {
    border: 1px solid var(--border-color);
    border-left: 3px solid var(--accent);
    border-radius: 4px;
    padding: 6px 10px;
    background: var(--bg-secondary);
  }
  .dots::after {
    content: '…';
    animation: pulse 1.2s ease-in-out infinite;
  }
  @keyframes pulse {
    50% {
      opacity: 0.3;
    }
  }
  @media (prefers-reduced-motion: reduce) {
    .dots::after {
      animation: none;
    }
  }
  .item {
    display: flex;
    gap: 6px;
    align-items: flex-start;
  }
  .own-words {
    display: flex;
    flex-direction: column;
    gap: 4px;
    font-size: calc(12 * var(--px));
    color: var(--fg-muted);
  }
  .own-words .last {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    gap: 6px;
  }
  .item.changed textarea {
    border-color: var(--accent-yellow);
  }
  .pill {
    font-size: calc(10 * var(--px));
    border: 1px solid var(--border-color);
    border-radius: 8px;
    padding: 0 6px;
    color: var(--fg-muted);
    white-space: nowrap;
  }
  textarea {
    width: 100%;
    box-sizing: border-box;
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    padding: 5px 7px;
    font: inherit;
    resize: vertical;
  }
  .log summary {
    cursor: pointer;
    color: var(--fg-muted);
  }
  .log ol {
    margin: 4px 0;
    padding-left: 20px;
  }
  .log .a {
    font-weight: 600;
  }
  .log .n {
    color: var(--fg-muted);
  }
  .copybox {
    margin-top: 4px;
    font-family: var(--font-mono);
    min-height: 80px;
  }
  footer {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 6px;
    position: sticky;
    bottom: 0;
    background: var(--bg-primary);
    padding: 6px 0 2px;
    border-top: 1px solid var(--border-color);
  }
  /* The scroller's own padding lies below the footer: without this a strip of the next question shows there. */
  footer::after {
    content: '';
    position: absolute;
    inset: 100% 0 auto;
    height: 10px;
    background: inherit;
  }
  .spacer {
    flex: 1;
  }
  .hint {
    color: var(--fg-muted);
    font-size: calc(11 * var(--px));
  }
  /*
   * In the holder's row this hint has what the buttons leave, whole or not at all: it never costs them a second row. Without
   * the room its words go to a second line, which is cut off.
   */
  .keys.if-room {
    display: flex;
    flex: 1 1 0;
    flex-wrap: wrap;
    place-content: flex-start flex-end;
    min-width: 0;
    height: 1lh;
    overflow: hidden;
  }
  .keys.if-room::before {
    content: '';
    height: 100%;
  }
  @media (pointer: coarse) {
    .keys,
    .keys.if-room {
      display: none;
    }
  }
  /* A narrow panel: the count on a line above the buttons, so that they need no third row. */
  @container (max-width: 420px) {
    .count.held {
      order: -1;
      flex-basis: 100%;
    }
    .spacer.held,
    .keys.held {
      display: none;
    }
  }
  .btn {
    border: 1px solid var(--border-color);
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border-radius: 4px;
    padding: 4px 12px;
    min-height: 32px;
    font: inherit;
    cursor: pointer;
    touch-action: manipulation;
  }
  .btn:hover:not(:disabled) {
    background: var(--bg-hover);
  }
  .btn.primary {
    background: var(--accent);
    border-color: var(--accent);
    color: var(--bg-primary);
    font-weight: 600;
  }
  .btn:disabled {
    opacity: 0.5;
    cursor: default;
  }
  .link {
    border: none;
    background: none;
    padding: 0 4px;
    color: var(--accent);
    cursor: pointer;
    font: inherit;
    font-size: 0.95em;
  }
  .error {
    color: var(--accent-red);
  }
  .error.held {
    order: -1;
    flex-basis: 100%;
  }
</style>
