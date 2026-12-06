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
   * that terminal forward; the answer goes to that owner, whatever terminal has focus. A post that is a
   * live surface (a form, an interview round) draws the surface itself here, in the column, and earlier
   * posts of its thread (an interview's answered rounds) follow it as the record. Nothing here takes focus
   * on its own.
   *
   * The body is drawn by RichBody, the one body renderer for notices and questions (markdown, diagrams,
   * charts, trees and math, sanitized).
   */
  import { posts, inQueue, type Post } from '$lib/stores/posts.svelte';
  import { surfaces } from '$lib/stores/surfaces.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { openNode } from '$lib/utils/rail-open';
  import { surfaceHostKey } from '$lib/utils/post-open';
  import { locateOwner } from '$lib/utils/post-owner';
  import SurfaceCard from '$lib/components/surfaces/SurfaceCard.svelte';
  import { railClock } from '$lib/stores/rail.svelte';
  import RichBody from '$lib/components/rich/RichBody.svelte';
  import { ago } from '$lib/utils/review-list';
  import { frameDocument } from '$lib/components/surfaces/SurfaceFrame.svelte';
  import { noticeHeadline, noticeStateWord, openNoticePage, pressNoticeAction, type NoticeViewerHost } from '$lib/utils/notice-acts';
  import { answerSummary, closedWord, initialChoices, surfaceAnswerActions } from '$lib/utils/post-answer';
  import RoundCard from './RoundCard.svelte';
  import type { EditRoundHost } from '$lib/stores/edit-rounds.svelte';

  interface Props {
    post: Post;
    /** False for a copy of a post that left (shown, marked, never acted on). */
    live?: boolean;
    overlays?: NoticeViewerHost & Partial<EditRoundHost>;
    /** Reports a refusal (null clears it). */
    onError?: (message: string | null) => void;
    /** Called after a dismissal went through. */
    onDismissed?: () => void;
  }

  let { post, live = true, overlays, onError = () => {}, onDismissed = () => {} }: Props = $props();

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
  const owner = $derived(locateOwner(post));
  const asker = $derived(post.from.name ?? post.from.agent ?? 'a terminal');

  /** The HTML page fetched to show here, for the post version it was fetched for. */
  let page = $state<{ key: string; html: string } | null>(null);
  const pageKey = $derived(`${post.hostKey}\u0000${post.id}\u0000${post.updatedAt}`);
  const pageHtml = $derived(page && page.key === pageKey ? page.html : null);

  // The answer being written: a fresh post (or a re-post under its key) starts from its recommendation.
  let choices = $state<string[]>([]);
  let text = $state('');
  let sending = $state(false);
  let draftFor = '';
  $effect(() => {
    const key = `${post.hostKey}\u0000${post.id}\u0000${post.createdAt}`;
    if (key === draftFor) return;
    draftFor = key;
    choices = initialChoices(post.question);
    text = '';
  });

  const takesAnswer = $derived(open && post.answerable);
  const surfaceActions = $derived(surfaceAnswerActions(post));
  const answeredLine = $derived(answerSummary(post));
  const ended = $derived(closedWord(post));
  const canSend = $derived(
    !sending && (post.question
      ? choices.length > 0 || (post.question.freeText && text.trim().length > 0)
      : text.trim().length > 0)
  );

  function toggle(id: string) {
    if (!post.question) return;
    if (post.question.multiple) choices = choices.includes(id) ? choices.filter((c) => c !== id) : [...choices, id];
    else choices = choices[0] === id ? [] : [id];
  }

  async function send(input: Parameters<typeof posts.answer>[1]) {
    sending = true;
    const refused = await posts.answer(post, input);
    sending = false;
    onError(refused);
  }

  async function dismiss() {
    const refused = await posts.dismiss([post]);
    onError(refused);
    if (!refused) onDismissed();
  }

  async function openPage() {
    if (!post.readAt) void posts.markRead([post]).then(onError);
    const key = pageKey;
    const got = await openNoticePage(post, overlays);
    if (!got) onError('That page could not be loaded.');
    else if ('html' in got) page = { key, html: got.html };
  }
</script>

<div class="post-card" data-testid="post-card" data-post-id={post.id} data-state={post.state} data-owner={post.from.processId} tabindex="-1">
  <p class="asker" data-testid="post-asker">
    <span class="who">{asker}</span>
    <span class="where">{post.projectName} · {hostLabelOf(post.hostKey)}</span>
    <span class="grow"></span>
    {#if owner}
      <button type="button" class="link" data-testid="post-owner-link" title="Bring the terminal that asked forward"
        onclick={() => openNode({ to: 'process', desktopId: owner.desktopId, processId: owner.processId })}>Show terminal</button>
    {:else}
      <span class="muted">its terminal is not on a desktop</span>
    {/if}
  </p>
  <div class="scroll" class:stale={!live}>
    <article class="doc">
      <h2 class="title" class:unread={!post.readAt && open}>{noticeHeadline(post)}</h2>
      <p class="meta">
        {post.from.name ?? post.from.agent ?? 'a terminal'}{#if post.category} · {post.category}{/if}
        · {ago(post.updatedAt, railClock.now)}{#if post.updatedAt !== post.createdAt} (updated){/if}{#if noticeStateWord(post)} · {noticeStateWord(post)}{/if}
      </p>
      {#if post.summary && post.title}<p class="summary" data-testid="notice-column-summary">{post.summary}</p>{/if}
      {#if post.body && !(liveSurface && live)}
        <!-- Markdown with diagrams, charts, trees and math; untrusted, sanitized (RichBody). -->
        <!-- A Program Question body never fetches (spec, Body): inline images only. -->
        <RichBody markdown={post.body} testid="notice-column-body" remoteImages={!post.round} />
      {/if}
    </article>

    {#if liveSurface && live}
      <!-- The surface itself, drawn in the column (never beside its terminal): answered through it, to its owner. -->
      <div class="live-surface" data-testid="post-live-surface"><SurfaceCard surface={liveSurface} bare /></div>
    {/if}

    {#if post.round}
      <RoundCard {post} {live} overlays={overlays?.openEditor ? (overlays as EditRoundHost) : undefined} {onError} />
    {/if}

    {#if post.question}
      <fieldset class="question" data-testid="post-question" disabled={!takesAnswer || sending}>
        <legend class="sr-only">{post.question.multiple ? 'Choose any' : 'Choose one'}</legend>
        {#each post.question.options as o (o.id)}
          {@const picked = choices.includes(o.id) || post.answer?.choices.includes(o.id)}
          <button
            type="button"
            class="option"
            class:picked
            role={post.question.multiple ? 'checkbox' : 'radio'}
            aria-checked={picked ? 'true' : 'false'}
            data-testid="post-option"
            data-option={o.id}
            onclick={() => toggle(o.id)}
          >
            <span class="label">{o.label}{#if post.question.recommended.includes(o.id)}<span class="rec" title="The agent's recommendation"> · recommended</span>{/if}</span>
            {#if o.detail}<span class="detail">{o.detail}</span>{/if}
          </button>
        {/each}
      </fieldset>
    {/if}

    {#if takesAnswer && (post.replyable || post.question?.freeText)}
      <label class="reply">
        <span class="sr-only">{post.question ? 'Anything to add' : 'Reply'}</span>
        <textarea
          rows="3"
          maxlength="4000"
          placeholder={post.question ? (post.question.options.length ? 'Anything to add (optional)' : 'Your answer') : `Reply to ${post.from.name ?? 'the agent'}…`}
          data-testid="post-reply"
          bind:value={text}
          disabled={sending}
        ></textarea>
      </label>
    {/if}

    {#if answeredLine}
      <p class="answered" data-testid="post-answered">{answeredLine}</p>
    {:else if ended}
      <p class="answered" data-testid="post-ended">{ended}</p>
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

    {#if pageHtml}
      <iframe class="page" title={noticeHeadline(post)} sandbox="allow-scripts" referrerpolicy="no-referrer" srcdoc={frameDocument(pageHtml)}></iframe>
    {/if}
  </div>

  {#if live}
    <div class="acts">
      {#if takesAnswer && (post.question || post.replyable)}
        <button
          type="button"
          class="primary"
          data-testid="post-send"
          disabled={!canSend}
          onclick={() => void send({ choices, text })}
        >{post.question ? 'Answer' : 'Send reply'}</button>
      {/if}
      {#if takesAnswer && !(liveSurface && live)}
        {#each surfaceActions as a (a.id)}
          <button type="button" class:primary={a.style === 'primary'} data-testid="post-surface-action" disabled={sending} onclick={() => void send({ actionId: a.id })}>{a.label}</button>
        {/each}
      {/if}
      {#if post.hasHtml && !pageHtml}
        <button type="button" onclick={() => void openPage()}>Open page</button>
      {/if}
      {#if open}
        {#each post.actions as a (a.id)}
          <button
            type="button"
            class:pressed={post.pressed?.actionId === a.id}
            title={a.effect === 'event' ? undefined : a.effect}
            onclick={() => void pressNoticeAction(post, a.id, a.effect, overlays).then(onError)}
          >{a.label}</button>
        {/each}
      {/if}
      <span class="grow"></span>
      {#if open && !post.readAt}
        <button type="button" class="link" onclick={() => void posts.markRead([post]).then(onError)}>Mark read</button>
      {/if}
      {#if open}
        <button type="button" class="link" onclick={() => void dismiss()}>Dismiss</button>
      {/if}
    </div>
  {/if}
</div>

<style>
  .post-card {
    flex: 1;
    min-height: 0;
    display: flex;
    flex-direction: column;
  }
  .post-card:focus {
    outline: none;
  }
  .asker {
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
    white-space: nowrap;
  }
  .where,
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
    min-height: 0;
    overflow: auto;
    padding: 10px 14px;
    display: flex;
    flex-direction: column;
    gap: 10px;
  }
  .scroll.stale {
    opacity: 0.75;
  }
  .doc {
    max-width: 72ch;
    font-size: 13px;
    line-height: 1.5;
    color: var(--text-primary);
  }
  .title {
    margin: 0 0 2px;
    font-size: 1.15em;
    font-weight: 500;
  }
  .title.unread {
    font-weight: 700;
  }
  .summary {
    margin: 0 0 10px;
    color: var(--text-primary);
    font-style: italic;
  }
  .meta {
    margin: 0 0 10px;
    color: var(--text-muted);
    font-size: var(--fs-meta);
  }
  .question {
    display: flex;
    flex-direction: column;
    gap: 4px;
    margin: 0;
    padding: 0;
    border: none;
    max-width: 72ch;
  }
  .option {
    display: flex;
    flex-direction: column;
    align-items: flex-start;
    gap: 2px;
    padding: 6px 10px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--bg-primary);
    color: var(--text-primary);
    font: inherit;
    text-align: left;
    cursor: pointer;
  }
  .option.picked {
    border-color: var(--accent-blue);
    background: var(--bg-hover);
  }
  .option:disabled {
    cursor: default;
  }
  .rec {
    color: var(--accent-blue);
    font-size: var(--fs-meta);
  }
  .detail {
    color: var(--text-muted);
    font-size: var(--fs-meta);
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
  }
  .answered {
    margin: 0;
    color: var(--text-muted);
  }
  .page {
    flex: 1;
    min-height: 320px;
    width: 100%;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--bg-primary);
  }
  .acts {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 6px;
    padding: 6px 10px;
    border-top: 1px solid var(--border);
  }
  .acts button:not(.link) {
    padding: 2px 10px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--bg-primary);
    color: var(--text-primary);
    font: inherit;
    cursor: pointer;
  }
  .acts button.primary {
    border-color: var(--accent-blue);
  }
  .acts button:disabled {
    opacity: 0.5;
    cursor: default;
  }
  .acts button.pressed {
    border-color: var(--accent-blue);
  }
  .grow {
    flex: 1;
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
    white-space: nowrap;
  }
</style>
