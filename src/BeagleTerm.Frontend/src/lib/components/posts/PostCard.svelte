<script lang="ts">
  /**
   * One post, read in full: what an agent posted to the user, whatever it is — a status update, a direct
   * answer, "your action needed", a question with options, a plain question that takes a reply, or a surface
   * it waits on. The ONE card: the desktop's notice column renders it, and every view of the posts store
   * (the rail's queue, the Inbox, the review archive) opens into it.
   *
   * It only renders and sends the user's acts — the daemon decided what the post is and whether it takes an
   * answer (`answerable`, `replyable`); the answer is sent through the posts store and delivered by the daemon
   * (the event `surface_ask` reads, or the poster's mailbox). A post that is closed shows how it ended.
   *
   * Every card says who asked — the agent and terminal, the project, the host — with a link that brings
   * that terminal or chat forward; the answer goes to that owner, whatever terminal has focus. A post that is a
   * live surface (a form, an interview round) draws the surface itself here, in the column, and earlier
   * posts of its thread (an interview's answered rounds) follow it as the record. Nothing here takes focus
   * on its own.
   *
   * The body is drawn by RichBody, the one body renderer for notices and questions (markdown, diagrams,
   * charts, trees and math, sanitized).
   */
  import { onDestroy } from 'svelte';
  import When from '$lib/components/When.svelte';
  import { posts, inQueue, putsQuestion, type Post } from '$lib/stores/posts.svelte';
  import { cardDrafts, draftKeyOf } from '$lib/stores/post-drafts';
  import { surfaces } from '$lib/stores/surfaces.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { surfaceHostKey } from '$lib/utils/post-open';
  import { isChatCaller } from '$lib/utils/chat-caller';
  import { goLabel, goToTerminal, leadsToChat, offersTerminal, terminalOf } from '$lib/utils/post-owner';
  import SurfaceCard from '$lib/components/surfaces/SurfaceCard.svelte';
  import { railClock } from '$lib/stores/rail.svelte';
  import RichBody from '$lib/components/rich/RichBody.svelte';
  import { ago } from '$lib/utils/review-list';
  import PageReader from '$lib/components/surfaces/PageReader.svelte';
  import { postPageKey } from '$lib/stores/pages';
  import { saveToComputer } from '$lib/utils/save-local';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import { noticeHeadline, noticeStateWord, pressNoticeAction, type NoticeViewerHost } from '$lib/utils/notice-acts';
  import { sayLater } from '$lib/utils/say-later';
  import { acceptedWord, answerSummary, awaitsWord, choicesOfDraft, choicesWhileWriting, closedWord, draftOfChoices, initialChoices, interviewQuestionOf, surfaceAnswerActions, textOf, unsentWord } from '$lib/utils/post-answer';
  import ChoiceKind from '$lib/components/surfaces/interview/kinds/ChoiceKind.svelte';
  import type { Draft } from '$lib/components/surfaces/interview/interview-model';
  import OptionalMark from '$lib/components/OptionalMark.svelte';
  import RoundCard from './RoundCard.svelte';
  import { uiActionsStore } from '$lib/stores/ui-actions.svelte';
  import GivenNote from './GivenNote.svelte';
  import PanelActs from './PanelActs.svelte';
  import AgentCacheNote from '$lib/components/AgentCacheNote.svelte';
  import SnoozeControl from './SnoozeControl.svelte';
  import ErrandActs from './ErrandActs.svelte';
  import { openPage } from '$lib/stores/browser-open';
  import { errandWaits } from '$lib/stores/post-model';
  import { saysTitle } from '$lib/components/surfaces/page-heading';
  import { given } from '$lib/stores/given.svelte';
  import { questionFiles } from '$lib/stores/question-files';
  import { postQuestion, takesFiles } from '$lib/utils/question-files';
  import { createFileIntake } from '$lib/utils/file-intake.svelte';
  import QuestionFiles from './QuestionFiles.svelte';
  import { HOLD_MS } from '$lib/utils/question-hold.svelte';
  import { postExtrasFor } from '$lib/utils/post-extras';
  import type { EditRoundHost } from '$lib/stores/edit-rounds.svelte';

  interface Props {
    post: Post;
    /** False for a copy of a post that left (shown, marked, never acted on). */
    live?: boolean;
    overlays?: NoticeViewerHost & Partial<EditRoundHost>;
    /** Reports a refusal (null clears it). */
    onError?: (message: string | null) => void;
    /** Called after a dismissal went through, with the post that was dismissed: the holder may show another by then. */
    onDismissed?: (dismissed: Post) => void;
    /** False where the holder draws its own Dismiss. */
    showDismiss?: boolean;
    /**
     * The holder's "mark read and move on" (the notice column's): Mark read is then always drawn on a notice and
     * does this, as the holder's own header button does. Without it Mark read only marks read, and only while unread.
     */
    onMarkRead?: () => void;
    /** Called as the user puts it off: the holder moves on. */
    onSnoozed?: () => void;
  }

  let { post, live = true, overlays, onError: tell, onDismissed = () => {}, showDismiss = true, onMarkRead, onSnoozed = () => {} }: Props = $props();

  /** What a press could not do, said here when whoever shows the card does not say it (the carousel). */
  let refusal = $state<string | null>(null);
  /**
   * A card is one post for its whole life (its holders key it), so what comes back after it left is about a post no longer
   * on screen: not for the holder to show on the one that is.
   */
  let gone = false;
  let name = '';
  $effect(() => {
    name = noticeHeadline(post);
  });
  onDestroy(() => { gone = true; });
  function onError(message: string | null) {
    if (gone) {
      if (message) void sayLater(name, message);
    } else if (tell) tell(message);
    else refusal = message;
  }

  const open = $derived(live && inQueue(post));
  /** The live surface this post is, when its emitter still shows it: drawn here, answered here. */
  const liveSurface = $derived(post.surface && post.from.processId
    ? surfaces.all.find((x) => x.ownerProcessId === post.from.processId && x.id === post.surface!.id && surfaceHostKey(x) === post.hostKey && x.state !== 'closed') ?? null
    : null);
  /** Earlier posts of the same thread from the same owner (an interview's answered rounds), newest first. */
  const earlier = $derived(post.thread && post.from.processId
    ? [...posts.all, ...posts.closed]
        .filter((p, i, all) => all.findIndex((q) => q.id === p.id && q.hostKey === p.hostKey) === i)
        .filter((p) => p.id !== post.id && p.hostKey === post.hostKey && p.thread === post.thread && p.from.processId === post.from.processId && p.createdAt < post.createdAt)
        .sort((a, b) => b.createdAt.localeCompare(a.createdAt))
    : []);
  /** The terminal it leads to: the one it is about, else its asker's. */
  const leadsTo = $derived(terminalOf(post));
  /** An action this window ran asks from a headless command: it is on no desktop by design, so that is not news. */
  const fromActionRun = $derived(!!post.from.processId && uiActionsStore.runs.some((r) => r.processId === post.from.processId));
  /** The card of the live surface: its buttons are drawn in the row under everything. */
  let surfaceCard = $state<ReturnType<typeof SurfaceCard> | null>(null);
  let roundCard = $state<ReturnType<typeof RoundCard> | null>(null);
  const roundAct = $derived(roundCard?.main() ?? null);
  const asker = $derived(post.from.name ?? post.from.agent ?? 'a terminal');
  const askedFrom = $derived([post.projectName, hostLabelOf(post.hostKey), post.category].filter(Boolean).join(' \u00b7 '));

  /** The page it is about, to read here beside its question: a notice's own, or what a closed surface showed. */
  const pageKey = $derived(liveSurface && live ? null : postPageKey(post));
  /** What the page shown here begins with. */
  let heading = $state<string | null>(null);
  /** Longer than a few lines: it scrolls with the rest instead of having a scrollbar of its own. */
  const longTitle = $derived(noticeHeadline(post).length > 240);
  const titleOnPage = $derived((pageKey !== null || liveSurface !== null) && saysTitle(heading, noticeHeadline(post)));
  async function savePage(html: string, name: string) {
    const where = await saveToComputer({ text: html, name });
    if (where) notificationStore.showToast('Saved to this computer', where, 'success');
  }

  // The answer being written: a fresh post (or a re-post under its key) starts from its recommendation.
  // The choice is drawn by the interview's option cards, so it is held as their draft.
  let draft = $state<Draft>({});
  const multiple = $derived(post.question?.multiple === true);
  const choices = $derived(choicesOfDraft(draft, multiple));
  let text = $state('');
  let sending = $state(false);
  let draftFor = '';
  $effect(() => {
    const key = draftKeyOf(post);
    if (key === draftFor) return;
    draftFor = key;
    const kept = cardDrafts.get(key);
    draft = kept?.draft ?? draftOfChoices(initialChoices(post.question), post.question?.multiple === true);
    text = kept?.text ?? '';
  });
  // Kept as it is written: Esc takes the card away, not what was filled in.
  $effect(() => {
    const now = { draft: $state.snapshot(draft) as Draft, text };
    if (!draftFor || !post.answerable) return;
    // One nobody touched takes no place among the few that are kept.
    const touched = text.trim() !== '' || choices.join('\u0000') !== initialChoices(post.question).join('\u0000');
    if (touched || cardDrafts.get(draftFor)) cardDrafts.keep(draftFor, now);
  });

  function write(now: string) {
    const after = choicesWhileWriting(post.question, choices, text, now, draft.touched === true);
    if (after !== choices) draft = draftOfChoices(after, multiple);
    text = now;
  }

  const takesAnswer = $derived(open && post.answerable);
  /** The files on this question. A live surface has its own place for them, on its card. */
  const files = $derived(takesAnswer && !liveSurface && takesFiles(post) ? questionFiles.of(postQuestion(post)) : null);
  const intake = createFileIntake({
    takes: () => files !== null && !sending,
    attach: (list, folders) => files?.add(list, folders),
    offer: (list) => files?.offer(list)
  });
  /**
   * An answer given while this host was away: where it stands, also on a question that was taken back meanwhile. Once the post shows
   * an answer, only that this one arrived: an earlier one that came too late is not what it was answered with.
   */
  const sentLater = $derived(given.find('answer', post.hostKey, post.id));
  const kept = $derived(!post.answer || sentLater?.state === 'delivered' ? sentLater : undefined);
  const surfaceActions = $derived(surfaceAnswerActions(post));
  const answeredLine = $derived(answerSummary(post));
  const ended = $derived(closedWord(post));
  const awaits = $derived(awaitsWord(post));
  const body = $derived(textOf(post));
  /** Typed here, but the post stopped taking a reply first (its terminal ended): kept to read and copy. */
  const unsent = $derived(open && !kept && text.trim() ? unsentWord(post) : null);
  /** Beside options, the words go with a choice or in place of one; with nothing to choose they are the answer. */
  const wordsOptional = $derived((post.question?.options.length ?? 0) > 0);
  const canSend = $derived(
    !sending && !files?.blocked && (!!files?.items.length || (post.question
      ? choices.length > 0 || (post.question.freeText && text.trim().length > 0)
      : text.trim().length > 0))
  );

  const question = $derived(interviewQuestionOf(post, noticeHeadline(post)));
  /** How it was answered, for the cards of a post that no longer takes an answer. */
  const answeredDraft = $derived(post.answer ? draftOfChoices(post.answer.choices, multiple) : null);

  async function send(input: Parameters<typeof posts.answer>[1]) {
    sending = true;
    // Taken now: the card can be on another question by the time the answer is in.
    const answered = draftKeyOf(post);
    const refused = await posts.answer(post, input);
    sending = false;
    if (!refused) cardDrafts.forget(answered);
    onError(refused);
  }

  /** The button pressed here whose host has not answered yet: it says so at once, and none can be pressed twice. */
  let pressing = $state<{ on: string; actionId: string | null } | null>(null);
  const cardOf = (p: Post) => `${p.hostKey}\u0000${p.id}`;
  const pressed = $derived(pressing?.on === cardOf(post) ? pressing : null);
  const pressingId = $derived(pressed?.actionId ?? null);
  /** The press that was refused here: its post may say pressed all the same (its terminal ended meanwhile). */
  let refusedAt = $state<string | null>(null);
  const accepted = $derived(refusedAt === cardOf(post) ? null : acceptedWord(post));
  /** What the daemon asked and did itself is settled by the press; an agent's buttons can be pressed again. */
  const noticeActions = $derived(open && !post.pressed?.said ? post.actions : []);

  async function pressAction(button: HTMLElement, actionId: string, effect: string) {
    if (pressed) return;
    const on = cardOf(post);
    pressing = { on, actionId };
    refusedAt = null;
    onError(null);
    // The button is off now and may go: the keyboard stays in the card.
    if (document.activeElement === button) button.closest<HTMLElement>('.post-card')?.focus();
    try {
      const refused = await pressNoticeAction(post, actionId, effect, overlays);
      if (!refused) return;
      if (gone || on === cardOf(post)) {
        refusedAt = on;
        onError(refused);
      }
      // The question may have been asked anew with the refusal: the second press of a double click is not for that one.
      pressing = { on, actionId: null };
      await new Promise((r) => setTimeout(r, HOLD_MS));
    } finally {
      if (pressing?.on === on) pressing = null;
    }
  }

  async function dismiss() {
    const dismissed = post;
    const refused = await posts.dismiss([dismissed]);
    onError(refused);
    if (!refused) onDismissed(dismissed);
  }

  function snooze(until: number | null) {
    void posts.snooze([post], until).then(onError);
    if (until !== null) onSnoozed();
  }

</script>

{#snippet title()}
  <h2 class="title" class:stale={!live} class:unread={!post.readAt && open} class:sr-only={titleOnPage}>{noticeHeadline(post)}</h2>
{/snippet}

<div class="post-card" data-testid="post-card" data-post-id={post.id} data-session-manager-id={post.sessionManagerId} data-state={post.state} data-owner={post.from.processId} tabindex="-1" {...intake.on}>
  <p class="asker" data-testid="post-asker">
    <span class="who" title={asker}>{asker}</span>
    <span class="where" title={askedFrom}>{askedFrom}</span>
    <span class="when">{' '}·{' '}<When at={post.updatedAt}>{ago(post.updatedAt, railClock.now)}</When>{#if post.updatedAt !== post.createdAt}{' (updated)'}{/if}{#if noticeStateWord(post)}{` \u00b7 ${noticeStateWord(post)}`}{/if}</span>
    {#if offersTerminal(leadsTo)}
      <button type="button" class="link" data-testid="post-owner-link"
        title={leadsTo.name !== null ? 'Bring the terminal this is about forward' : leadsToChat(leadsTo) ? 'Bring the chat that asked forward' : 'Bring the terminal that asked forward'}
        onclick={() => void goToTerminal(leadsTo).then(onError)}>{goLabel(leadsTo)}</button>
    {:else if leadsTo && !fromActionRun}
      <span class="muted">{isChatCaller(post.from.processId ?? '') ? 'its chat is not open in this window' : 'its terminal is not on a desktop'}</span>
    {/if}
  </p>
  {#if refusal}<p class="refusal" role="alert" data-testid="post-refusal">{refusal}</p>{/if}
  <!-- Above the scroll: with the focus on an option far down a long text, the question is still there to read. Where the page
       below begins with the same words they are said once, by the page; a screen reader still has them here. -->
  {#if !longTitle}{@render title()}{/if}
  <div class="scroll" class:stale={!live} class:with-page={!!pageKey}>
    {#if longTitle}{@render title()}{/if}
    <article class="doc">
      {#if post.summary && post.title && post.summary !== noticeHeadline(post)}<p class="summary" data-testid="notice-column-summary">{post.summary}</p>{/if}
      {#if body && !(liveSurface && live)}
        <!-- Markdown with diagrams, charts, trees and math; untrusted, sanitized (RichBody). -->
        <!-- A Program Question body never fetches (spec, Body): inline images only. -->
        <RichBody markdown={body} testid="notice-column-body" remoteImages={!post.round} />
      {/if}
    </article>

    {#if live}
      <!-- What another part of the app adds to this post (post-extras: registered by the feature, never named here). -->
      {#each postExtrasFor(post) as Extra, i (i)}<Extra {post} />{/each}
    {/if}

    {#if liveSurface && live}
      <!-- The surface itself, drawn in the column (never beside its terminal): answered through it, to its owner. -->
      <div class="live-surface" data-testid="post-live-surface"><SurfaceCard bind:this={surfaceCard} surface={liveSurface} bare ownRow={false} onheading={(h) => (heading = h)} /></div>
    {/if}

    {#if pageKey}
      <div class="page" data-testid="post-page">
        <PageReader title={noticeHeadline(post)} {pageKey} load={(onProgress) => posts.page(post, onProgress)} place={`${post.hostKey}/${post.id}`} save={savePage}
          onheading={(h) => (heading = h)} />
      </div>
    {/if}

    <div class="asks">
    {#if post.round}
      <RoundCard bind:this={roundCard} ownRow={false} {files} {post} {live} overlays={overlays?.openEditor ? (overlays as EditRoundHost) : undefined} {onError} />
    {/if}

    {#if post.question}
      <fieldset class="question" data-testid="post-question" disabled={!takesAnswer || sending}>
        <legend class="sr-only">{post.question.multiple ? 'Choose any' : 'Choose one'}</legend>
        {#if question}
          {#if answeredDraft && !takesAnswer}
            <ChoiceKind {question} draft={answeredDraft} locked />
          {:else}
            <ChoiceKind {question} bind:draft locked={!takesAnswer || sending} />
          {/if}
        {/if}
      </fieldset>
    {/if}

    {#if takesAnswer && (post.replyable || post.question?.freeText)}
      <label class="reply">
        {#if wordsOptional}
          <span class="words">Something else, or anything to add <OptionalMark /></span>
        {:else}
          <span class="sr-only">{post.question ? 'Your own words' : 'Reply'}</span>
        {/if}
        <textarea
          rows="3"
          maxlength="4000"
          placeholder={post.question ? (wordsOptional ? 'In your own words' : 'Your answer') : `Reply to ${post.from.name ?? 'the agent'}…`}
          data-testid="post-reply"
          bind:value={() => text, write}
          disabled={sending}
        ></textarea>
      </label>
    {/if}

    {#if files}
      <QuestionFiles {files} disabled={sending} dropping={intake.dropping} />
    {/if}

    {#if kept}
      <GivenNote item={kept} hostKey={post.hostKey} list={given} />
    {/if}
    {#if answeredLine}
      <p class="answered" data-testid="post-answered">{answeredLine}</p>
    {:else if unsent}
      <div class="unsent" role="alert" data-testid="post-unsent">
        <p>{unsent}</p>
        <blockquote data-testid="post-unsent-text">{text}</blockquote>
      </div>
    {:else if ended && !accepted}
      <p class="answered" data-testid="post-ended">{ended}</p>
    {:else if awaits}
      <p class="answered" data-testid="post-awaits">{awaits}</p>
    {/if}

    {#if earlier.length}
      <section class="thread" aria-label="Earlier in this thread" data-testid="post-thread">
        <h3>Earlier in this thread</h3>
        <ul>
          {#each earlier as e (e.id)}
            <li data-testid="post-thread-item"><span class="t">{noticeHeadline(e)}</span> <span class="muted">{answerSummary(e) ?? closedWord(e) ?? e.state}</span></li>
          {/each}
        </ul>
      </section>
    {/if}
    </div>
  </div>

  <!-- Below the scroll, where the button was: at the end of a long text nobody would see it. -->
  {#if accepted}
    <p class="accepted" role="status" data-testid="post-accepted"><span aria-hidden="true">&#x2713;</span> {accepted}</p>
  {/if}

  {#if takesAnswer}
    <AgentCacheNote agentId={post.from.processId} inset />
  {/if}
  {#if live}
    <PanelActs card={liveSurface ? surfaceCard : null}>
      {#if roundAct}
        <button type="button" class="primary" data-testid={roundAct.testid} disabled={roundAct.disabled} onclick={roundAct.run}>{roundAct.label}</button>
      {/if}
      {#if takesAnswer && (post.question || post.replyable)}
        <button
          type="button"
          class="primary"
          data-testid="post-send"
          disabled={!canSend}
          onclick={() => void send({ choices, text })}
        >{post.question ? 'Answer' : 'Send reply'}</button>
      {/if}
      {#if takesAnswer && !liveSurface}
        {#each surfaceActions as a (a.id)}
          <button type="button" class:primary={a.style === 'primary'} data-testid="post-surface-action" disabled={sending || !!files?.blocked} onclick={() => void send({ actionId: a.id })}>{a.label}</button>
        {/each}
      {/if}
      {#each noticeActions as a (a.id)}
        <button
          type="button"
          class:pressed={post.pressed?.actionId === a.id}
          class:chosen={pressingId === a.id}
          title={a.effect === 'event' ? undefined : a.effect}
          disabled={pressed !== null}
          aria-busy={pressingId === a.id || undefined}
          onclick={(e) => void pressAction(e.currentTarget, a.id, a.effect)}
        >{pressingId === a.id ? 'Sending…' : a.label}</button>
      {/each}
      {#if open && post.errand}
        <ErrandActs errand={post.errand} open={(url) => openPage({ url, sessionManagerId: post.sessionManagerId })} done={() => posts.errandDone(post)} onerror={onError} />
      {/if}
      {#if open && onMarkRead && !putsQuestion(post) && !errandWaits(post)}
        <button type="button" class="link" data-testid="post-mark-read" title="Mark read and go to the next message"
          onclick={() => onMarkRead()}>Mark read</button>
      {:else if open && !errandWaits(post) && (!post.cleared || post.snoozedUntil)}
        <button type="button" class="link" data-testid="post-mark-read" onclick={() => void posts.clear([post]).then(onError)}>Mark read</button>
      {/if}
      {#if open && showDismiss && !errandWaits(post)}
        <button type="button" class="link" onclick={() => void dismiss()}>Dismiss</button>
      {/if}
      {#if open && (post.snoozable || post.snoozedUntil)}
        <SnoozeControl until={post.snoozedUntil} {snooze} />
      {/if}
    </PanelActs>
  {/if}
</div>

<style>
  .post-card {
    container-type: inline-size;
    flex: 1;
    min-height: 0;
    /* Only when its fixed rows leave the text less than .scroll's least height. */
    overflow-y: auto;
    display: flex;
    flex-direction: column;
  }
  .post-card:focus {
    outline: none;
  }
  .asker {
    flex: none;
    display: flex;
    align-items: baseline;
    gap: 8px;
    margin: 0;
    padding: 4px 14px;
    border-bottom: 1px solid var(--border);
    font-size: var(--fs-meta);
    min-width: 0;
  }
  .who {
    font-weight: 600;
    color: var(--text-primary);
    flex: 0 100 auto;
    min-width: 6ch;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .asker .link {
    flex: none;
  }
  /* One line: the name gives way first, then the place. The time and the state are never cut off. */
  .where {
    flex: 0 1 auto;
    min-width: 4ch;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--text-muted);
  }
  .when {
    flex: none;
    margin-right: auto;
    white-space: nowrap;
    color: var(--text-muted);
  }
  .refusal {
    margin: 0;
    padding: 4px 14px;
    color: var(--accent-red);
    font-size: var(--fs-meta);
  }
  .muted {
    color: var(--text-muted);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .thread h3 {
    margin: 0 0 4px;
    font-size: var(--fs-meta);
    color: var(--text-muted);
    font-weight: 600;
  }
  .thread ul {
    margin: 0;
    padding-left: 16px;
  }
  .scroll {
    flex: 1;
    min-height: 80px;
    overflow: auto;
    padding: 8px 14px 10px;
    display: flex;
    flex-direction: column;
    gap: 10px;
  }
  .scroll.stale {
    opacity: 0.75;
  }
  /* Code wraps to the panel's width; a table that does not fit scrolls sideways in its own box, and only a very long word breaks. */
  .scroll .doc :global(table) {
    display: block;
    max-width: 100%;
    overflow: auto hidden;
  }
  .scroll .doc :global(:is(th, td)) {
    max-width: 36ch;
    overflow-wrap: break-word;
  }
  .scroll .doc :global(pre) {
    overflow: visible;
    white-space: pre-wrap;
    overflow-wrap: anywhere;
  }
  .doc {
    max-width: 72ch;
    font-size: 13px;
    line-height: 1.5;
    color: var(--text-primary);
  }
  .title {
    flex: none;
    margin: 0;
    padding: 10px 14px 0;
    max-width: calc(72ch + 28px);
    font-size: calc(var(--font-size) * 1.07);
    line-height: 1.4;
    font-weight: 500;
    color: var(--text-primary);
  }
  /* Nothing but its page: no empty line above it. */
  .doc:not(:has(:global(*))) {
    display: none;
  }
  .scroll > .title {
    padding: 0;
  }
  /* What is asked, and how it was answered. */
  .asks {
    display: flex;
    flex-direction: column;
    gap: 10px;
    min-width: 0;
  }
  .asks:not(:has(:global(*))) {
    display: none;
  }
  .title.stale {
    opacity: 0.75;
  }
  .title.unread {
    font-weight: 700;
  }
  .summary {
    margin: 0 0 10px;
    color: var(--text-primary);
    font-style: italic;
  }
  .question {
    display: block;
    margin: 0;
    padding: 0;
    border: none;
    min-width: 0;
  }
  .words {
    display: block;
    margin-bottom: 4px;
    color: var(--fg-muted);
    font-size: 0.9em;
  }
  .reply textarea {
    width: 100%;
    max-width: 72ch;
    box-sizing: border-box;
    padding: 6px 8px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--bg-primary);
    color: var(--text-primary);
    font: inherit;
    resize: vertical;
    /* Brought into view with its focus ring. */
    scroll-margin: 6px;
  }
  .answered {
    margin: 0;
    color: var(--text-muted);
  }
  .accepted {
    flex: none;
    margin: 0 14px 8px;
    padding: 8px 10px;
    border: 1px solid var(--accent-green);
    border-radius: 4px;
    color: var(--text-primary);
    font-weight: 600;
  }
  .unsent p {
    margin: 0 0 6px;
    color: var(--text-primary);
  }
  .unsent blockquote {
    margin: 0;
    padding: 6px 10px;
    border-left: 2px solid var(--border);
    color: var(--text-primary);
    white-space: pre-wrap;
    overflow-wrap: anywhere;
    user-select: text;
  }
  .page {
    flex: none;
    min-width: 0;
    border: 1px solid var(--border);
    border-radius: 4px;
    /* The panel's padding is above what sticks to its top. */
    --page-bar-top: -8px;
  }
  /* Only its test's handle: the surface card itself is the item in the column. */
  .live-surface {
    display: contents;
    --page-bar-top: -8px;
  }
  /* Where there is room, the page and beside it what is asked about it, which stays while the page scrolls. */
  @container (min-width: 900px) {
    .scroll.with-page:has(> .asks > :global(*)) {
      display: grid;
      grid-template-columns: minmax(0, 5fr) minmax(300px, 3fr);
      align-content: start;
      gap: 10px 14px;
    }
    .scroll.with-page > :global(*) {
      grid-column: 1;
    }
    .scroll.with-page > .asks {
      grid-column: 2;
      grid-row: 1 / span 40;
      align-self: start;
      position: sticky;
      top: 0;
    }
    :global([data-wide-page]) .scroll.with-page:has(> .asks > :global(*)) {
      grid-template-columns: minmax(0, 1fr);
    }
    :global([data-wide-page]) .scroll.with-page > .asks {
      grid-column: 1;
      grid-row: auto;
      position: static;
    }
  }
  .link {
    border: none;
    background: transparent;
    color: var(--accent-blue);
    font: inherit;
    cursor: pointer;
    padding: 0 2px;
  }
  .sr-only {
    position: absolute;
    width: 1px;
    height: 1px;
    overflow: hidden;
    clip: rect(0 0 0 0);
    padding: 0;
    white-space: nowrap;
  }
</style>
