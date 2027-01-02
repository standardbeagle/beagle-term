<script lang="ts">
  /**
   * One inbox row on the phone. A question is answered here with a tap (an agent's own `surface_ask`
   * actions, a post's options, its reply box); a terminal that waits shows the redacted prompt lines the
   * daemon read off its screen, and opens the terminal view (`TerminalView.svelte`, W5) where the phone types. A
   * PowerShell console command's prompt (its host notice) is answered here as a form (`ConsolePromptCard`): a secret one
   * only with Face ID / a fingerprint, each time. A terminal's own password prompt is never typed into from here.
   *
   * A consent card ("allow another client to type into this terminal?") is answered here only with Face ID / a
   * fingerprint, each time (`store.answerConsent` → `approvals.ts`); a remote host's card says to answer it there.
   *
   * A post, an agent's ended turn or a terminal's ask can be cleared: the ✕ button (always there, 44px) clears it on its
   * host at once (`store.dismiss`); a sideways swipe hides it with a few seconds of Undo before it is cleared
   * (`store.swipeClear`). Either way it is gone in the desktop window and after a reload. Clearing a waiting question
   * answers nothing: it leaves Needs you, and stays answerable here in its project's messages.
   *
   * What the user has picked is this row's own state until it is sent; the store holds the rest, the typed text too
   * (a post whose terminal ends moves section, and the words must not go with the old row).
   */
  import { getContext, untrack } from 'svelte';
  import { askText } from '$lib/utils/ask-text';
  import StateRing from '$lib/components/StateRing.svelte';
  import RichBody from '$lib/components/rich/RichBody.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { acceptedWord, answerSummary, awaitsWord, choicesWhileWriting, closedWord, initialChoices, OWN_WORDS, OWN_WORDS_ALONE, surfaceAnswerActions, takesOwnWords, textOf, unsentWord } from '$lib/utils/post-answer';
  import type { ActivityState } from '$lib/utils/activity-state';
  import { noStatusWord } from '$lib/utils/activity-why';
  import { HOLD_MS } from '$lib/utils/question-hold.svelte';
  import { asksForPlan, postSection, type Post } from '$lib/stores/post-model';
  import { postPageKey } from '$lib/stores/pages';
  import { saveText } from '../save-text';
  import { openOnPhone, openUrlOnPhone } from '../open-link';
  import { PROOF_NOTICE } from '$lib/utils/proof';
  import MobileProof from './MobileProof.svelte';
  import { ago, clearsByReading, dismissible, postHeadline, postIsToReview, type InboxRow } from '../inbox-model';
  import type { MobileInboxStore } from '../mobile-inbox.svelte';
  import { swipeToDismiss } from '../swipe-dismiss';
  import { swipePanel, type SwipeDirection } from '$lib/utils/swipe-gesture';
  import { quickAnswersFromLines } from '../screen-model';
  import { quickReplies } from '../quick-replies.svelte';
  import { ASK_COMPUTER_LINK, linkRouteOf, type AskComputerLink } from '../computer-link';
  import { cardAccessibleName, cardIdentity, chosenName, type CardIdentity } from '$lib/utils/card-identity';
  import { cardFactsOf, phoneCardOf } from '../card-facts';
  import { paneTileState } from '$lib/utils/tile-header';
  import CardHeader from './CardHeader.svelte';
  import PromptCacheNote from '$lib/components/PromptCacheNote.svelte';
  import GivenNote from '$lib/components/posts/GivenNote.svelte';
  import QuickReplies from './QuickReplies.svelte';
  import HeldNotice from './HeldNotice.svelte';
  import OptionalMark from '$lib/components/OptionalMark.svelte';
  import MicButton from './MicButton.svelte';
  import ConsolePromptCard from './ConsolePromptCard.svelte';
  import MobileInterview from './MobileInterview.svelte';
  import QuestionFiles from '$lib/components/posts/QuestionFiles.svelte';
  import { takesFiles } from '$lib/utils/question-files';
  import { FILES_SCOPE } from '../file-transfer.svelte';
  import MobileRound from './MobileRound.svelte';
  import SnoozeControl from '$lib/components/posts/SnoozeControl.svelte';
  import ErrandActs from '$lib/components/posts/ErrandActs.svelte';
  import { postIsInterview } from '$lib/utils/post-placement';
  import { promptIdOf } from '../console-prompt';

  interface Props {
    store: MobileInboxStore;
    row: InboxRow;
    /** A tapped notification points here: brought into view and marked. */
    focused?: boolean;
    /** The current panel of the Needs you round (needs-round.svelte.ts). */
    current?: boolean;
    /** It was skipped this round: still waiting, after the others. */
    skipped?: boolean;
    /** Skip: the round's next row, this one to the back. Given in Needs you only. */
    onskip?: () => void;
    /** A swipe on a Needs you panel: left / right page, up skips a question or dismisses a notice. */
    onswipe?: (direction: SwipeDirection) => void;
    /** Focus went into the row: it becomes the current panel. */
    onfocusin?: () => void;
  }

  let { store, row, focused = false, current = false, skipped = false, onskip, onswipe, onfocusin }: Props = $props();

  let article = $state<HTMLElement | null>(null);
  $effect(() => {
    if (focused) article?.scrollIntoView?.({ block: 'center', behavior: 'smooth' });
  });

  const status = $derived(store.rowStatus(row.key));
  const busy = $derived(status?.busy === true);
  let errandRefused = $state<string | null>(null);

  const ring = $derived.by((): ActivityState | null => {
    if (row.section === 'needs') return 'needs-input';
    if (row.section === 'working') return row.kind === 'terminal' && row.stalled ? 'stalled' : 'working';
    if (row.section === 'idle') return 'ready';
    return null;
  });

  // --- a post -----------------------------------------------------------------------------------
  const post = $derived(row.kind === 'post' ? row.post : null);
  /** A console command's prompt, named by its host notice: answered here, as a form. */
  const consolePrompt = $derived(!!post && promptIdOf(post) !== null);
  /** The surface's last field is for the user's own words: it goes with whichever button they press. */
  const ownWords = $derived(takesOwnWords(post?.surface));
  /** Whether this phone may send files (its Transfer files permission); null until that is known. */
  let mayAttach = $state<boolean | null>(null);
  const askable = $derived(!!post && !consolePrompt && takesFiles(post));
  $effect(() => {
    if (askable) void store.deviceScopes().then((s) => (mayAttach = s.includes(FILES_SCOPE))).catch(() => (mayAttach = false));
  });
  const files = $derived(post && askable && mayAttach ? store.filesOf(post) : null);
  const actions = $derived(post ? surfaceAnswerActions(post).filter((a) => a.id !== OWN_WORDS_ALONE || !ownWords || text.trim() || files?.items.length) : []);
  const question = $derived(post?.question ?? null);
  const canWrite = $derived(!!post && (post.replyable || question?.freeText === true));
  /** A call to act with no question: its own event actions, and "Got it". */
  const noticeActs = $derived(
    post && !post.question && !post.surface && !post.round && !post.replyable
      ? post.actions.filter((a) => a.effect === 'event')
      : []
  );
  /** It takes an answer in this row: it needs the user, or it was cleared unanswered and stands in its project's messages. */
  const toAnswer = $derived(row.section === 'needs' || (row.kind === 'post' && (row.section === 'notice' || row.section === 'snoozed') && clearsByReading(row)));
  /** A program's questions, answered here; its edits and offers need the computer's editor. */
  const asksRound = $derived(post?.round?.protocol === 'question');
  /** An agent's interview round, drawn by the window's own page. */
  const interview = $derived(post && postIsInterview(post) ? post.surface : null);
  /** The page it is about (a report, a design): read in the whole screen, and fetched only then. */
  const pageKey = $derived(post ? postPageKey(post) : null);
  /** It asks in a way the phone cannot answer (an edit or offer round, a page of the agent's own). */
  const answerElsewhere = $derived(
    !!post && toAnswer && !!((post.round && !asksRound) || (post.surface && !interview && actions.length === 0 && !pageKey))
  );

  let reading = $state(false);

  /** An earlier answer given while this host was away that did not arrive: why, above the question it may be answered again in. */
  const ended = $derived(post && toAnswer ? store.given?.find('answer', post.hostKey, post.id) : undefined);

  let picked = $state<string[]>([]);
  /** The user chose, so what they write leaves the choice alone. */
  let chose = false;
  const text = $derived(store.draft(row.key));
  /** Typed here, but the post stopped taking a reply first (its terminal ended): kept to read and copy. */
  const unsent = $derived(post && text.trim() ? unsentWord(post) : null);
  let seeded = $state<string | null>(null);
  $effect(() => {
    // Start from the poster's recommendation, once per question: one posted again in place is another.
    const asked = post ? `${post.id}\u0000${post.postedAt}` : null;
    if (question && seeded !== asked) {
      seeded = asked;
      chose = false;
      // Words kept from before are the answer so far; no option goes with them until the user picks one again.
      picked = untrack(() => text).trim() ? [] : initialChoices(question);
    }
  });

  function toggle(id: string): void {
    if (!question) return;
    chose = true;
    if (!question.multiple) picked = [id];
    else picked = picked.includes(id) ? picked.filter((x) => x !== id) : [...picked, id];
  }

  function write(now: string): void {
    picked = choicesWhileWriting(question, picked, text, now, chose);
    store.setDraft(row.key, now);
  }

  async function send(p: Post): Promise<void> {
    const err = await store.answer(p, { choices: picked, text });
    if (!err) store.setDraft(row.key, '');
  }

  /** The notice button pressed last: it says that it is on its way. */
  let pressing = $state<string | null>(null);
  let held = $state(false);
  async function pressNotice(p: Post, actionId: string): Promise<void> {
    if (held) return;
    pressing = actionId;
    const refused = await store.press(p, actionId);
    pressing = null;
    if (!refused) return;
    // It may have been asked anew with the refusal: the second tap of a double tap is not for that one.
    held = true;
    setTimeout(() => (held = false), HOLD_MS);
  }

  async function press(p: Post, actionId: string): Promise<void> {
    const err = await store.answer(p, { actionId, ...(ownWords && text.trim() ? { values: { [OWN_WORDS]: text.trim() } } : {}) });
    if (!err && ownWords) store.setDraft(row.key, '');
  }

  const markdown = $derived.by(() => {
    if (!post) return '';
    const fromSurface = post.surface?.data && typeof post.surface.data.markdown === 'string' ? post.surface.data.markdown : '';
    return fromSurface || textOf(post) || '';
  });

  // --- a consent card ---------------------------------------------------------------------------
  const consent = $derived(row.kind === 'consent' ? row.consent : null);
  const consentPlace = $derived(consent ? store.place(consent.ownerProcessId) : undefined);

  // --- a terminal -------------------------------------------------------------------------------
  const activity = $derived(row.kind === 'post' || row.kind === 'consent' ? null : row.activity);
  const preview = $derived(activity ? store.preview(activity.processId) : undefined);
  const terminalWord = $derived.by(() => {
    if (!activity) return '';
    if (row.kind === 'outcome') return row.section === 'done' ? 'Finished its turn' : 'Asked you something';
    if (activity.state === 'needs-input') return 'Waiting for you';
    if (activity.state === 'working') {
      if (activity.background) return 'Working in background';
      return row.kind === 'terminal' && row.stalled ? 'No output for a while' : 'Working';
    }
    return noStatusWord(activity.agent, activity.state, activity.why) ?? 'Waiting for its next prompt';
  });

  /**
   * An agent waiting on a menu or a yes/no: its answers, read from the prompt preview, one tap each — the same keys
   * the terminal view's quick answers send (`store.quickKeys`). Only for an agent's terminal: a plain shell's keys
   * need Full terminal and the terminal view.
   */
  const oneTap = $derived(activity?.agent && row.section === 'needs' ? quickAnswersFromLines(preview) : []);
  /** The phone's quick replies, for an agent at (or asking from) its prompt with no menu to pick from. */
  const offersReplies = $derived(
    activity && activity.agent && !oneTap.length
      ? row.kind === 'outcome' || (row.section === 'needs' && activity.state !== 'working')
      : false
  );

  const when = $derived(ago(row.at, store.now));

  // --- who it is (card-identity.ts): every row leads with its project and agent --------------------
  /** The terminal the row is about: its own, a post's asker's, a consent card's held terminal. */
  const subjectId = $derived(activity?.processId ?? post?.from.processId ?? consent?.ownerProcessId ?? null);
  const linkRoute = $derived(linkRouteOf(activity?.via, post?.sessionManagerId, consent?.via));
  const askComputerLink = getContext<AskComputerLink | undefined>(ASK_COMPUTER_LINK);
  const askPageLink = askComputerLink && ((url: string) => askComputerLink({ url, processId: subjectId, sessionManagerId: linkRoute ?? null }));
  const look = $derived(subjectId ? store.look(subjectId) : undefined);
  const identity = $derived.by((): CardIdentity => {
    if (look) return look.identity;
    if (activity) return cardIdentity(cardFactsOf(activity, store.place(activity.processId), (store.showsHost?.(activity.hostKey) ?? false) ? hostLabelOf(activity.hostKey) : null));
    if (post) {
      const card = cardIdentity({
        project: post.projectName || null, branch: null, folder: null, agent: post.from.agent ?? null,
        host: (store.showsHost?.(post.hostKey) ?? false) ? hostLabelOf(post.hostKey) : null, desktop: null, given: chosenName(post.from.name, post.from.agent), pane: null, startedAt: null
      });
      // BeagleTerm asks itself for a plan: no terminal of it runs, so there is no "Shell" either.
      return asksForPlan(post) ? { ...card, agent: { ...card.agent, label: card.headline, mark: 'B' } } : card;
    }
    return cardIdentity({
      project: null, branch: null, folder: null, agent: null, host: (store.showsHost?.(consent?.hostKey) ?? false) ? hostLabelOf(consent?.hostKey) : null,
      desktop: consentPlace?.desktop ?? null, given: null, pane: null, startedAt: null
    });
  });
  const consoleState = $derived(activity && activity.state !== 'unknown' ? paneTileState(activity.state === 'idle' ? 'ready' : activity.state, 'shell').orb : null);
  const tell = $derived(look?.disambiguator ?? null);
  /**
   * Its line from the shared descriptor (`phoneCardOf`, the window Inbox card's compact subset): what it says it is
   * doing, else how long it has been on its task, else the work it holds — when that is not the headline again.
   */
  const task = $derived.by(() => {
    if (!activity) return null;
    const line = phoneCardOf(activity, hostLabelOf(activity.hostKey), activity.state, store.now).line;
    return line && line !== identity.headline ? line : null;
  });
  const stateWord = $derived(
    consent ? 'Asks for your permission'
      : post ? (post.snoozedUntil ? 'Snoozed' : row.section === 'needs' ? 'Asks you' : row.section === 'notice' ? (postIsToReview(post) && postSection(post) === 'needs' ? 'Something to do' : toAnswer ? 'Not answered' : post.readAt === null ? 'Unread' : 'Read') : 'Answered')
      : terminalWord
  );

  const canDismiss = $derived(dismissible(row));
  function dismiss(): void {
    void store.dismiss(row);
  }
</script>

<article
  bind:this={article}
  class="item"
  data-focused={focused || undefined}
  data-current={current || undefined}
  data-skipped={skipped || undefined}
  aria-current={current ? 'true' : undefined}
  onfocusin={onfocusin}
  onpointerdown={onfocusin}
  data-testid="mobile-row"
  data-row-key={row.key}
  data-kind={row.kind}
  data-section={row.section}
  data-surface-id={post?.surface?.id}
  data-link-process={subjectId}
  data-link-route={linkRoute}
  data-unread={row.section === 'notice' && post?.readAt === null ? 'true' : undefined}
  data-dismissible={canDismiss || undefined}
  aria-busy={busy}
  aria-label={cardAccessibleName(identity, stateWord, tell)}
  use:swipeToDismiss={{ enabled: !onswipe && canDismiss && !busy, onDismiss: () => store.swipeClear(row) }}
  use:swipePanel={{ enabled: !!onswipe && !busy, onSwipe: (d) => onswipe?.(d) }}
>
  {#if canDismiss}
    <button type="button" class="dismiss" disabled={busy} onclick={dismiss} aria-label="Clear" title="Clear"
      data-testid="mobile-dismiss">✕</button>
  {/if}
  {#if ring}<StateRing state={ring} announce={false} />{/if}

  <!-- What the user answers with: in the item, or below its page while that is read over the whole screen. -->
  {#snippet answers(post: Post)}
    {#if toAnswer && post.answerable}<PromptCacheNote record={store.promptCache(post.from.processId)} now={store.now} />{/if}
    {#if consolePrompt}
      <ConsolePromptCard {store} {post} />
    {:else if asksRound}
      <MobileRound {store} {post} {busy} {files} />
    {:else if interview}
      <MobileInterview {store} {post} asked={interview} {files} />
    {:else if actions.length}
      {#if ownWords}
        <label class="reply">
          <span class="words">In your own words <OptionalMark /></span>
          <textarea rows="2" bind:value={() => text, write} disabled={busy} data-testid="mobile-own-words"></textarea>
          <MicButton value={text} onvalue={write} disabled={busy} />
        </label>
      {/if}
      {#if files}<QuestionFiles {files} disabled={busy} touch />{/if}
      <div class="actions" role="group" aria-label="Answer">
        {#each actions as a (a.id)}
          <button type="button" class="act" data-style={a.style ?? 'default'} disabled={busy || !!files?.blocked}
            onclick={() => void press(post, a.id)}>{a.label}</button>
        {/each}
      </div>
    {:else if question && question.options.length}
      <div class="options" role={question.multiple ? 'group' : 'radiogroup'} aria-label="Choices">
        {#each question.options as o (o.id)}
          <button type="button" class="option" role={question.multiple ? 'checkbox' : 'radio'}
            aria-checked={picked.includes(o.id)} disabled={busy} onclick={() => toggle(o.id)}>
            <span class="label">{o.label}{#if question.recommended.includes(o.id)}<span class="rec">{' '}(recommended)</span>{/if}</span>
            {#if o.detail}<span class="detail">{o.detail}</span>{/if}
          </button>
        {/each}
      </div>
    {/if}

    {#if canWrite}
      <label class="reply">
        {#if question?.options.length}
          <span class="words">Something else, or anything to add <OptionalMark /></span>
        {:else}
          <span class="visually-hidden">Your answer</span>
        {/if}
        <textarea rows="2" bind:value={() => text, write} placeholder={post.replyable && !question ? 'Reply…' : question?.options.length ? 'In your own words' : 'Your answer'} disabled={busy}></textarea>
        <MicButton value={text} onvalue={write} disabled={busy} />
      </label>
    {/if}

    {#if (question && (question.options.length || question.files) && !actions.length) || canWrite}
      {#if files && !actions.length}<QuestionFiles {files} disabled={busy} touch />
      {:else if question?.files && mayAttach === false}<p data-testid="mobile-files-denied">It asks for a file. This phone may not send files: allow Transfer files for it on the computer, or answer there.</p>{/if}
      <div class="actions">
        <button type="button" class="act" data-style="primary" data-testid="mobile-send" disabled={busy || !!files?.blocked || (!picked.length && !text.trim() && !files?.items.length)}
          onclick={() => void send(post)}>Send</button>
      </div>
    {/if}

    {#if post.errand}
      <div class="actions">
        <ErrandActs touch errand={post.errand} disabled={busy} open={(url) => openUrlOnPhone(hostLabelOf(post.hostKey), url)} done={() => store.errandDone(post)}
          onerror={(m) => (errandRefused = m)} />
      </div>
      {#if errandRefused}<p class="error" role="alert">{errandRefused}</p>{/if}
    {/if}
    {#if noticeActs.length || (!post.errand && post.kind === 'action' && !post.question && !post.surface && !post.replyable && !post.round)}
      <div class="actions">
        {#each noticeActs as a (a.id)}
          <button type="button" class="act" disabled={busy || held} aria-busy={(busy && pressing === a.id) || undefined}
            onclick={() => void pressNotice(post, a.id)}>{busy && pressing === a.id ? 'Sending…' : a.label}</button>
        {/each}
        <button type="button" class="act" data-style="primary" data-testid="mobile-got-it" disabled={busy} onclick={() => void store.markRead(post)}>Got it</button>
      </div>
    {/if}

    {#if answerElsewhere}
      <p class="note">Answer this one on your computer.</p>
    {:else if awaitsWord(post)}
      <p class="note" data-testid="mobile-awaits">{awaitsWord(post)}</p>
    {/if}
  {/snippet}

  {#if consent}
    <div class="meta-id"><CardHeader {identity} disambiguator={tell} trailing={when} trailingAt={row.at} {consoleState} /></div>
    <h3 class="headline" data-swipe-handle={onswipe ? '' : undefined}>{consent.title ?? 'Allow another client to use this terminal?'}</h3>
    {#if consent.markdown}
      <RichBody class="body consent-body" markdown={consent.markdown} maxDiagrams={0} />
    {/if}
    {#if consent.via || !store.canApprove}
      <p class="note" data-testid="mobile-consent-elsewhere">Answer this one on {consent.via ? 'that computer' : 'your computer'}.</p>
    {:else}
      <div class="actions" role="group" aria-label="Answer with Face ID or fingerprint">
        <button type="button" class="act" data-style="danger" disabled={busy}
          onclick={() => void store.answerConsent(consent, true)} data-testid="mobile-consent-allow">Allow (Face ID)</button>
        <button type="button" class="act" data-style="primary" disabled={busy}
          onclick={() => void store.answerConsent(consent, false)} data-testid="mobile-consent-deny">Deny (Face ID)</button>
      </div>
      <p class="note">Each answer asks for Face ID or your fingerprint. Leaving it declines it.</p>
    {/if}
  {:else if post}
    <div class="meta-id"><CardHeader {identity} disambiguator={tell} trailing={when} trailingAt={row.at} {consoleState} /></div>
    <h3 class="headline" data-swipe-handle={onswipe ? '' : undefined}>{postHeadline(post)}</h3>

    {#if pageKey}
      <div class="actions">
        <button type="button" class="act" data-testid="mobile-open-page" aria-haspopup="dialog" onclick={() => (reading = true)}>Read the page</button>
      </div>
      {#if reading}
        {#snippet asked()}{@render answers(post)}{/snippet}
        {#await import('$lib/components/surfaces/PageReader.svelte')}
          <p class="note" role="status">Loading the page…</p>
        {:then { default: PageReader }}
          <PageReader title={postHeadline(post)} {pageKey} load={(onProgress) => store.page(post, onProgress)} data={post.surface?.data ?? undefined}
            place={`${post.hostKey}/${post.id}`} save={saveText} openLink={openOnPhone(hostLabelOf(post.hostKey), askPageLink)}
            onaction={post.surface && post.answerable && !interview ? (actionId, values) => store.answer(post, { actionId, ...(values ? { values } : {}) }) : undefined}
            below={toAnswer ? asked : undefined} onback={() => (reading = false)} />
        {:catch}
          <p class="error" role="alert">The page could not be opened. Close it and try again.</p>
        {/await}
      {/if}
    {/if}

    {#if post.category === PROOF_NOTICE && post.itemId}<MobileProof {store} hostKey={post.hostKey} itemId={post.itemId} />{/if}
    {#if ended}<GivenNote item={ended} hostKey={post.hostKey} list={store.given} />{/if}
    {#if toAnswer}
      {#if markdown && markdown.trim() !== postHeadline(post)}
        <RichBody class="body" markdown={markdown} maxDiagrams={2} />
      {/if}
      {#if !reading}{@render answers(post)}{/if}
    {:else if row.section === 'notice' || row.section === 'snoozed'}
      <!-- A project's message that only informs: read or not is the daemon's readAt, which looking at the sheet sets. -->
      {#if markdown && markdown.trim() !== postHeadline(post)}
        <RichBody class="body" markdown={markdown} maxDiagrams={2} />
      {/if}
      {#if noticeActs.length}
        <div class="actions">
          {#each noticeActs as a (a.id)}
            <button type="button" class="act" disabled={busy || held} aria-busy={(busy && pressing === a.id) || undefined}
              onclick={() => void pressNotice(post, a.id)}>{busy && pressing === a.id ? 'Sending…' : a.label}</button>
          {/each}
        </div>
      {/if}
    {:else if post.round}
      <MobileRound {store} {post} {busy} />
    {:else}
      <p class="outcome" data-testid="mobile-answered">{answerSummary(post) ?? (status?.error ? null : acceptedWord(post)) ?? closedWord(post) ?? 'Done.'}</p>
    {/if}
    {#if unsent}
      <div class="unsent" role="alert" data-testid="mobile-unsent">
        <p class="note">{unsent}</p>
        <blockquote>{text}</blockquote>
      </div>
    {/if}
    {#if post.snoozable || post.snoozedUntil}
      <div class="acts"><SnoozeControl touch until={post.snoozedUntil} disabled={busy} snooze={(until) => void store.snooze(post, until)} /></div>
    {/if}
  {:else if activity}
    <div class="meta-id"><CardHeader {identity} disambiguator={tell} trailing={when} trailingAt={row.at} {consoleState} /></div>
    <h3 class="headline" data-swipe-handle={onswipe ? '' : undefined}>{terminalWord}</h3>
    {#if task}<p class="task" data-testid="mobile-card-task" title={task}>{task}</p>{/if}
    {#if row.kind === 'outcome' && activity.outcome?.said}
      <p class="said">{activity.outcome.said}</p>
    {:else if row.section === 'needs' && askText(activity.evidence)}
      <p class="said">{askText(activity.evidence)}</p>
    {/if}
    {#if row.section === 'needs' && preview?.length}
      <pre class="preview" data-testid="mobile-preview">{preview.join('\n')}</pre>
    {/if}
    {#if oneTap.length}
      <div class="actions" role="group" aria-label="Answer" data-testid="mobile-one-tap">
        {#each oneTap as a (a.keys)}
          <button type="button" class="act" disabled={busy} data-keys={a.keys} data-testid="mobile-one-tap-answer"
            onclick={() => void store.quickKeys(activity, a.keys, row.key)}>{a.label}</button>
        {/each}
      </div>
    {:else if offersReplies}
      <QuickReplies replies={quickReplies.list} disabled={busy} onreply={(t) => void store.quickReply(activity, t, row.key)} />
    {/if}
    <div class="acts">
      <button type="button" class="act" data-style={row.section === 'needs' ? 'primary' : undefined}
        onclick={() => store.open(activity.processId)} data-testid="mobile-open-terminal">
        {row.section === 'needs' && activity.agent ? 'Open and answer' : 'Open terminal'}
      </button>
      {#if row.section === 'needs'}
        <button type="button" class="act" disabled={busy} data-testid="mobile-ignore"
          title="Nothing this terminal asks is raised again until you turn it back on, under Ignored"
          onclick={() => void store.ignore(activity, true, row.key)}>Ignore</button>
      {/if}
    </div>
  {/if}

  {#if onskip}
    <div class="round">
      {#if skipped}<span class="again">Skipped earlier</span>{/if}
      <button type="button" class="skip" data-testid="mobile-skip" disabled={busy} onclick={onskip} aria-keyshortcuts="S"
        title="Skip: answer it after the others. Nothing is sent; it stays waiting.">Skip</button>
    </div>
  {/if}

  {#if status?.held && status.error}
    <div class="held" role="alert" data-testid="mobile-row-held">
      <HeldNotice text={status.error} words={status.held.request.words} {busy} onaccept={() => void store.typeAnyway(row.key)} />
      <button type="button" class="drop" onclick={() => store.dismissHeld(row.key)} aria-label="Do not type it" data-testid="mobile-held-dismiss">✕</button>
    </div>
  {:else if status?.error}
    <p class="error" role="alert">{status.error}</p>
  {/if}
</article>

<style>
  /* The card in front: an outline clear of the card's own state ring, so the needs ring's orange and the focus
     green never touch in one doubled frame. */
  .item[data-current] {
    outline: 2px solid var(--focus-ring, var(--accent));
    outline-offset: 3px;
  }

  /* A panel's title is its grip: a drag that starts there is the swipe's in every direction (up skips or
     dismisses), so the page cannot take it as a scroll. Anywhere else on the card a vertical drag scrolls. */
  .item :global([data-swipe-handle]) {
    touch-action: none;
  }

  .item :global(button:focus-visible),
  .item :global(textarea:focus-visible) {
    outline: 2px solid var(--accent, var(--intent-info));
    outline-offset: 2px;
  }

  .round {
    display: flex;
    align-items: center;
    gap: 8px;
    justify-content: flex-end;
  }

  .again {
    color: var(--text-muted);
    font-size: 13px;
  }

  /* Secondary: a quiet text button, never the answer's fill. */
  .skip {
    min-height: 44px;
    padding: 0 14px;
    border: 1px solid var(--border);
    border-radius: 10px;
    background: transparent;
    color: var(--text-primary);
    font: inherit;
    font-size: 15px;
    touch-action: manipulation;
  }

  .item[data-focused] {
    border-color: var(--accent, var(--intent-info));
    box-shadow: 0 0 0 2px var(--accent, var(--intent-info));
  }

  .item {
    position: relative;
    /* A vertical drag scrolls the inbox; a sideways one is the row's swipe (swipe-dismiss.ts). */
    touch-action: pan-y;
    display: flex;
    flex-direction: column;
    gap: 8px;
    padding: 12px 14px;
    border-radius: 14px;
    background: var(--surface-raised);
    border: 1px solid var(--border);
    min-width: 0;
  }

  /* An unread project message: the accent rule the desktop's queue gives an unread row, gone once it is read anywhere. */
  .item[data-unread] {
    border-left: 3px solid var(--accent, var(--intent-info));
  }

  .item[data-dismissible] .meta-id {
    padding-right: 40px;
  }

  .dismiss {
    position: absolute;
    top: 2px;
    right: 2px;
    width: 44px;
    height: 44px;
    border: none;
    border-radius: 12px;
    background: transparent;
    color: var(--text-muted);
    font: inherit;
    font-size: 18px;
    line-height: 1;
    touch-action: manipulation;
  }

  .dismiss:disabled {
    opacity: 0.4;
  }

  .task {
    margin: -4px 0 0;
    font-size: 14px;
    font-weight: 600;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .headline {
    font-size: 17px;
    font-weight: 600;
    overflow-wrap: anywhere;
  }

  .item :global(.body) {
    font-size: 15px;
    color: var(--text-primary);
    max-height: 40vh;
    overflow: auto;
    overflow-wrap: anywhere;
  }

  .actions {
    display: flex;
    flex-wrap: wrap;
    gap: 8px;
  }

  .act,
  .option {
    min-height: 44px;
    border-radius: 10px;
    font: inherit;
    border: 1px solid var(--border-strong);
    background: var(--surface-overlay);
    color: var(--text-primary);
    touch-action: manipulation;
  }

  .act {
    flex: 1 1 auto;
    min-width: 88px;
    padding: 0 16px;
    font-weight: 600;
  }

  .act[data-style='primary'] {
    background: var(--accent);
    border-color: var(--accent);
    color: var(--text-on-accent);
  }

  .act[data-style='danger'] {
    color: var(--intent-error);
    border-color: color-mix(in srgb, var(--intent-error) 50%, transparent);
  }

  .act:disabled,
  .option:disabled {
    opacity: 0.55;
  }

  .options {
    display: flex;
    flex-direction: column;
    gap: 6px;
  }

  .option {
    display: flex;
    flex-direction: column;
    align-items: flex-start;
    gap: 2px;
    padding: 10px 12px;
    text-align: left;
  }

  .option[aria-checked='true'] {
    border-color: var(--accent);
    box-shadow: inset 0 0 0 1px var(--accent);
  }

  .rec,
  .detail {
    color: var(--text-muted);
    font-size: 13px;
  }

  .reply {
    display: flex;
    flex-wrap: wrap;
    align-items: flex-end;
    gap: 8px;
  }

  .words {
    flex-basis: 100%;
    color: var(--fg-muted);
    font-size: 0.9rem;
  }

  .reply textarea {
    flex: 1;
    min-width: 0;
    width: 100%;
    min-height: 64px;
    padding: 10px 12px;
    border-radius: 10px;
    border: 1px solid var(--border-strong);
    background: var(--surface-base);
    color: var(--text-primary);
    font: inherit;
    resize: vertical;
  }

  .said {
    font-size: 15px;
    color: var(--text-primary);
    overflow-wrap: anywhere;
  }

  .preview {
    margin: 0;
    padding: 8px 10px;
    border-radius: 8px;
    background: var(--term-bg);
    color: var(--term-fg);
    font-family: var(--font-mono, ui-monospace, monospace);
    font-size: 12px;
    line-height: 1.35;
    white-space: pre-wrap;
    overflow-wrap: anywhere;
  }

  .unsent blockquote {
    margin: 6px 0 0;
    padding: 6px 10px;
    border-left: 2px solid var(--border);
    white-space: pre-wrap;
    overflow-wrap: anywhere;
    user-select: text;
  }

  .outcome,
  .note {
    font-size: 14px;
    color: var(--text-muted);
  }

  .drop {
    flex: none;
    min-width: 44px;
    min-height: 44px;
    border: none;
    background: transparent;
    color: inherit;
    font: inherit;
  }

  /* The terminal view's refused line, on a card. */
  .held {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 4px 4px 4px 10px;
    border-radius: 10px;
    border: 1px solid color-mix(in srgb, var(--intent-warning) 40%, transparent);
    background: var(--intent-warning-bg);
    font-size: 14px;
  }

  .error {
    font-size: 14px;
    color: var(--intent-error);
  }

  /* The card's own action row: its button sits on the left edge like every other row's controls. */
  .acts {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 8px;
  }

  /* A phone on its side: the question, two lines of its text and the first answer fit above the tabs; the rest of a
     long text scrolls in its own box. Answers sit side by side, since there is width and no height. */
  @media (orientation: landscape) and (max-height: 500px) {
    .item { gap: 6px; padding: 8px 14px; }
    .headline { font-size: 16px; line-height: 1.3; }
    .item :global(.body) { max-height: 48px; }
    .options { flex-direction: row; flex-wrap: wrap; }
    .option { flex: 1 1 30%; padding: 6px 12px; }
  }
  /* What is allowed must be in sight: a long line wraps, it does not run off the side. */
  .item :global(.consent-body pre) {
    white-space: pre-wrap;
    overflow-wrap: anywhere;
  }
</style>
