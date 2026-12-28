<script lang="ts">
  /**
   * Before and after a rebase, side by side, worked out by the host before anything is changed.
   * The right side can be edited: move, fold, reword, drop, and back through every step. That edits a draft on
   * the host, never the repository; Apply (HistoryApply) is what makes it real.
   */
  import { onDestroy, tick, untrack } from 'svelte';
  import type { GitClient } from '$lib/stores/git';
  import { normalizeRefill, panelArgs, refillRequest } from '$lib/stores/widget-refill';
  import { dropIndex } from '$lib/utils/drag-sort';
  import { startPointerDrag } from '$lib/utils/pointer-drag';
  import { refillOnChange } from './git-watch';
  import { DraftEditor } from './history-draft.svelte';
  import { actionForKey, editAll, foldAllInto, leads, moveAllAfter, putIn, reword, short, stepOf, type Action, type Chosen, type Edit } from './history-edit';
  import HistoryApply from './HistoryApply.svelte';
  import { foldAll, suggest, type Suggestion } from './history-suggest';
  import HistoryUnfinished from './HistoryUnfinished.svelte';
  import HistoryFind from './HistoryFind.svelte';
  import HistoryOpenFiles from './HistoryOpenFiles.svelte';
  import HistoryProposal from './HistoryProposal.svelte';
  import HistoryPush from './HistoryPush.svelte';
  import { Pusher } from './history-push.svelte';
  import HistoryQuestion from './HistoryQuestion.svelte';
  import HistorySplit from './HistorySplit.svelte';
  import HistoryTest from './HistoryTest.svelte';
  import HistoryTestRuns from './HistoryTestRuns.svelte';
  import { markText, Tester } from './history-test.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { managerConnectionKey } from '$lib/utils/connection';
  import { commitOf, moveInto, partText, pieceKey, splitOff, type ChangedFile } from './history-split';
  import { dateText, stamp } from '$lib/utils/formats.svelte';
  import { type Answer, answer, fileName, keyOf, type QuestionKey, type Take } from './history-answers';
  import { nextRead, type OnPanelData } from '$lib/utils/read-order';
  import {
    asItIs, barCells, baseName, count, extractHistory, fateText, fileStatus, findCommits, foldRuns, hasColumns, inPieces, inPlace, isRun, isSameList, layout,
    outcomeText, refusalText, requestedOnto, rowMiddle, textsOf, title, whoseAnswers, GAP, ROW, type HistoryRow, type ResultRow, type Run,
  } from './git-history';

  interface Props {
    data: Record<string, unknown>;
    client: GitClient;
    /** False while the hosting panel is frozen. */
    connected?: boolean;
    /** Hand a refreshed payload back to the panel, which owns `data`. */
    onData?: OnPanelData;
  }

  let { data, client, connected = true, onData }: Props = $props();

  /** The base asked for last; replies for an earlier one are dropped. Null = the host picks. */
  let wanted = $state<string | null>(untrack(() => requestedOnto(data)));
  /** The proposal asked for last, in the same way. */
  let looking: string | null = untrack(() => (extractHistory(data)?.proposal?.shown ? String(data.requestedProposal) : null));
  let typed = $state('');
  let loading = $state(false);
  let loadError = $state<string | null>(null);
  let selected = $state<string | null>(null);
  /** The other end of a selection of several commits on the right; `selected` is the end that moves. */
  let anchor = $state<string | null>(null);
  /** While B is held, the right side is the branch as it is. */
  let peeking = $state(false);
  /** The commits of the lines that were opened: they stay open. */
  let opened = $state.raw<ReadonlySet<string>>(new Set());
  const pusher = new Pusher();
  let filesOpen = $state(false);
  let branchNames = $state<string[]>([]);
  let run = 0;
  let shown = untrack(() => requestedOnto(data));
  /** The contents after a `pending` have not been seen yet. */
  let arriving = false;

  /** Answers being typed, by question, so that looking at another commit does not lose them. */
  const typing = new Map<string, string>();
  /** Whether to remember an answer that is not given yet, by question. */
  const ticked = new Map<string, boolean>();

  /** As the host sent it. */
  const sent = $derived(extractHistory(data));
  /** Another base was asked for from outside, and what is on screen is still from before. */
  const pending = $derived(!!data.pending);
  const failed = $derived(data.pending === 'failed');
  const draft = new DraftEditor(() => client, () => sent, () => void load(wanted), () => { run++; loading = false; });
  const plan = $derived(draft.plan);
  const preview = $derived(inPieces(sent, plan));
  const base = $derived(preview ? baseName(preview) : 'the new base');
  const result = $derived(preview && !preview.refusal && hasColumns(preview) ? layout(preview, plan) : null);
  const tester = new Tester(() => client, () => preview, () => {
    const target = client.target;
    const host = target && sessionManagerStore.getSessionManager(target.sessionManagerId);
    const key = host && managerConnectionKey(host);
    return key ? `${key} ${target.repoPath}` : null;
  });
  /** What is on screen is the draft as it is now, so that a mark stands beside the commit it is about. */
  const canTest = $derived(!!preview?.draft && !preview.refusal && preview.canTest && !!preview.resultCommits?.length);
  const showsTests = $derived(canTest && !peeking && !draft.updating);
  const markOf = (row: ResultRow) => (showsTests ? tester.markOf(row) : null);
  /** A commit that did not pass is never inside a line of many. */
  const fails = (hash: string): boolean => {
    const row = all?.after.find((r) => r.hash === hash);
    const mark = row && markOf(row);
    return mark === 'failed' || mark === 'not-run' || mark === 'unclear';
  };
  /** What is on screen, with every commit, also the ones a line stands for. */
  const all = $derived(result && peeking && preview ? asItIs(preview) : result);
  const columns = $derived(all && foldRuns(all, (h) => opened.has(h) || h === selected || h === anchor || h === writing || h === splitting || fails(h)));
  /** What an action on the selected commit is about, oldest first. */
  const chosen = $derived.by(() => {
    if (selected === null) return [];
    const rows = result?.after ?? [];
    const ends = [selected, anchor].map((h) => rows.findIndex((r) => r.hash === h));
    return ends.includes(-1) ? [selected] : rows.slice(Math.min(...ends), Math.max(...ends) + 1).map((r) => r.hash).reverse();
  });
  /** The same with what is folded into them, to mark on both sides. */
  const marked = $derived(new Set(chosen.length > 1
    ? result?.after.filter((r) => chosen.includes(r.hash)).flatMap((r) => r.sources.map((s) => s.hash)) : chosen));
  const selectedRow = $derived(preview?.rows.find((r) => r.hash === selected) ?? null);
  /** The commit it would be part of, or null when it is left out. */
  const selectedResult = $derived(resultWith(selected) ?? null);
  const texts = $derived(textsOf(preview, plan));
  const order = $derived(preview?.rows.map((r) => r.hash) ?? []);
  const subject = $derived(`${preview?.head} ${preview?.onto} ${preview?.proposal?.shown && preview.proposal.id}`);
  /** The user's choice for one list, or null: shown once it differs from the result. Not kept for
      another list, where a column that stays away could keep a dropped commit from being seen. */
  let choice = $state<{ of: string; on: boolean } | null>(null);
  const comparing = $derived(choice?.of === subject ? choice.on : null);
  /** The branch as it is now would be the same list twice. Not from what is on screen, so that a look with B moves nothing. */
  const folded = $derived(!(comparing ?? !(result && isSameList(result))));
  /** Commits that only the list of now has. */
  const leftOut = $derived(result ? result.before.length - new Set(result.after.flatMap((r) => r.sources.map((s) => s.hash))).size : 0);
  /** Room for the chosen commit beside the list. Text of files needs the whole width. */
  const beside = $derived.by(() => folded && !splittingNow
    && !(result?.after.find((r) => r.sources.some((s) => s.hash === selected))?.sources ?? [selectedRow]).some((s) => s?.questions.length));
  $effect.pre(() => {
    // The keys go on in the list that stays.
    const on = folded ? document.activeElement : null;
    if (!(on instanceof HTMLElement) || on.dataset.side !== 'before' || !root?.contains(on)) return;
    untrack(() => void focusRow('after', resultWith(on.dataset.hash ?? null)?.hash ?? result?.after[0]?.hash ?? ''));
  });
  const rightTitle = $derived(peeking ? 'Your branch without changes' : 'After the rebase');
  let root = $state<HTMLElement | null>(null);
  const listId = `history-bases-${crypto.randomUUID()}`;

  // The panel can be re-pointed from outside (Preview rebase on another branch).
  $effect(() => {
    const next = requestedOnto(data);
    const now = data;
    untrack(() => {
      if (now.pending === 'failed') return;
      if (now.pending) {
        // Also on the same base: a proposal that was looked at makes room for the user's own preview.
        run++;
        loading = false;
        wanted = shown = next;
        looking = null;
        arriving = true;
        return;
      }
      if (arriving) {
        // A restored panel had a proposal on screen, and its refreshes ask for that one again.
        arriving = false;
        looking = extractHistory(now)?.proposal?.shown ? String(now.requestedProposal) : null;
      }
      if (next === shown) return;
      shown = next;
      if (next === wanted) return;
      // Newer than a preview this view still waits for.
      run++;
      loading = false;
      wanted = next;
      looking = null;
    });
  });

  $effect(() => {
    if (!connected || !onData) return;
    const push = onData;
    return refillOnChange('gitHistory', client, () => ({ requestedOnto: wanted, requestedProposal: looking }), (next, read) => {
      if (requestedOnto(next) === wanted && (next.requestedProposal ?? null) === looking && draft.accepts(extractHistory(next))) push(next, read);
    });
  });

  const GONE = 'That proposal is no longer there. A newer one may have taken its place.';
  /** The host sends a text once, with the plan, not again with each commit it is used in. */
  const answerTexts = $derived(new Map(preview?.plan.answers?.map((a) => [keyOf(a), a.text])));

  /** The base of the user's own preview, from before a proposal was looked at. */
  let ownBase: string | null = null;

  async function look(id: string): Promise<void> {
    ownBase = preview?.onto ?? null;
    selected = anchor = folding = moving = null;
    await load(wanted, id);
    root?.querySelector<HTMLElement>('.proposal button:not(.commit)')?.focus();
  }

  async function settle(take: boolean): Promise<void> {
    const offer = preview?.proposal;
    if (!offer || loading) return;
    const mine = ++run;
    loading = true;
    loadError = null;
    const outcome = await client.call<{ accepted?: boolean }>('git:historySettle', { proposal: offer.id, take });
    if (mine !== run) return;
    loading = false;
    if (!outcome.ok) { loadError = outcome.error.message; return; }
    // On the base the proposal was made for, so that what was looked at is what the draft now shows.
    const accepted = outcome.value.accepted === true;
    await load(accepted && take && offer.onto !== ownBase ? offer.onto : wanted);
    if (!accepted) loadError ??= GONE;
  }

  async function load(onto: string | null, proposal: string | null = null): Promise<void> {
    const mine = ++run;
    const asked = nextRead();
    wanted = onto;
    looking = proposal;
    loading = true;
    loadError = null;
    const args = panelArgs('gitHistory', { requestedOnto: onto, requestedProposal: proposal });
    const request = refillRequest('gitHistory', args)!;
    const outcome = await client.call<Record<string, unknown>>(request.method, request.params);
    if (mine !== run) return;
    loading = false;
    if (outcome.ok) {
      onData?.(normalizeRefill('gitHistory', outcome.value, args), { asked });
      if (proposal && !extractHistory(outcome.value)?.proposal?.shown) {
        looking = null;
        loadError = GONE;
      }
    }
    else {
      // Still showing the earlier base, so that is the one to follow.
      wanted = requestedOnto(data);
      looking = preview?.proposal?.shown ? preview.proposal.id : null;
      if (outcome.error.code !== 'aborted') loadError = outcome.error.message;
    }
  }

  function submitBase(event: SubmitEvent): void {
    event.preventDefault();
    if (typed.trim()) void load(typed.trim());
  }

  async function loadBranchNames(): Promise<void> {
    if (branchNames.length || !connected) return;
    const outcome = await client.call<{ branches?: { name: string; isCurrent: boolean }[] }>('git:branches', { all: true });
    if (outcome.ok) branchNames = (outcome.value.branches ?? []).filter((b) => !b.isCurrent).map((b) => b.name);
  }

  function select(event: MouseEvent, hash: string): void {
    // Not every engine focuses a clicked button, and the keys act on the focused commit.
    (event.currentTarget as HTMLElement).focus();
    if (choosing) { goesInto(hash); return; }
    const end = event.shiftKey ? resultWith(hash)?.hash : undefined;
    const from = resultWith(selected)?.hash;
    if (end !== undefined && from !== undefined) { extend(from, end); return; }
    selected = selected === hash && chosen.length === 1 ? null : hash;
    anchor = null;
  }

  /** From the commit where the selection began, or `from` when nothing more is selected yet. */
  function extend(from: string, to: string): void {
    if (anchor === null || selected !== from) anchor = from;
    selected = to;
  }

  function openRun(run: Run, side: string): void {
    opened = new Set([...opened, ...run.hashes]);
    void focusRow(side, run.hash);
  }

  const canEdit = $derived(connected && draft.editable && !peeking && !pending);

  /** Without `take` the question is open again, also when the host remembers an answer. */
  function answerQuestion(question: QuestionKey, take?: Take, text?: string, remember: boolean | null = null): void {
    const used = preview?.rows.flatMap((r) => [...r.answered, ...r.questions]);
    draft.edit({ name: `${take ? 'Answered' : 'Asked again'}: ${fileName(question.path)}`, plan: answer(plan, question, take ?? (preview?.canRemember ? 'ask' : undefined), text ?? null, used, remember) });
    // Kept with a whole side: after Undo the text is there again.
    if (take === 'text') typing.delete(keyOf(question));
    // The button that was used goes, and the keys act on the focused commit.
    if (selected) void focusRow(selectedResult ? 'after' : 'before', selectedResult?.hash ?? selected);
    answeredIn = selected;
  }

  function askAgain(given: Answer): void {
    if (typeof given.remember === 'boolean') ticked.set(keyOf(given), given.remember);
    answerQuestion(given);
  }

  /** The commit whose edit is still being worked out. When nothing is left of it, its line on the right goes with the focus. */
  let answeredIn: string | null = null;
  $effect(() => {
    if (draft.updating || !answeredIn) return;
    const hash = answeredIn;
    answeredIn = null;
    if (selected === hash && !selectedResult && document.activeElement === document.body) void focusRow('before', hash);
  });

  /** The whole selection when the commit is part of it. */
  const targets = (hash: string): string[] => (chosen.includes(hash) ? chosen : [hash]);
  const editFor = (action: Action, hash: string) =>
    (canEdit && !(action === 'squash' && writingNow) ? editAll(action, plan, targets(hash), order, (p) => textsOf(preview, p)) : null);
  const quoted = (hash: string): string => `“${short(texts.subject(hash))}”`;
  /** The commit on the right that this one is, or is folded into. */
  function resultWith(hash: string | null): ResultRow | undefined {
    return all?.after.find((r) => r.sources.some((s) => s.hash === hash));
  }

  const suggestions = $derived(preview?.draft && !peeking ? suggest(plan, preview.rows, texts) : []);
  let allSuggestions = $state(false);
  const folds = $derived(suggestions.length && preview ? foldAll(plan, preview.rows, (p) => textsOf(preview, p)) : null);

  /** One suggestion, or every fold. The button that was used goes, and the keys act on a commit. */
  function take(one: Suggestion | null): void {
    if (!canEdit || writingNow) return;
    const made = one?.edit ?? folds;
    if (!made) return;
    folding = null;
    draft.edit({ name: made.name, plan: made.plan });
    selected = one ? one.target ?? one.hash : made.plan.steps.at(-1)?.[0] ?? null;
    anchor = null;
    // What was dropped is only on the left.
    if (selected) void focusRow(one && !one.target ? 'before' : 'after', selected);
    answeredIn = selected;
  }

  function act(action: Action, hash: string, refocus: boolean): void {
    const made = editFor(action, hash);
    if (!made) return;
    const about = targets(hash);
    const at = all?.after.findIndex((r) => about.includes(r.hash)) ?? -1;
    if (action === 'drop') {
      draft.edit(made);
      // A dropped commit has no row on the right any more: go on with the one that took its place.
      selected = all?.after[Math.min(at, all.after.length - 1)]?.hash ?? hash;
      anchor = null;
    } else apply(made, hash, action === 'up' || action === 'down');
    if (refocus && selected) void focusRow('after', selected);
  }

  /** The commit, or the whole selection it is part of when that `stays` together, is still selected after it. */
  function apply(made: Edit, hash: string, stays: boolean): void {
    const together = stays && chosen.length > 1 && chosen.includes(hash);
    draft.edit(made);
    if (together) return;
    anchor = null;
    selected = resultWith(hash)?.hash ?? hash;
  }

  /** An edit that is not one of the plain actions. */
  function make(made: Edit | null, hash: string, stays = false): void {
    if (!made || !canEdit) return;
    apply(made, hash, stays);
    if (selected) void focusRow('after', selected);
  }

  /** The one selected commit, when it can take a changed file. */
  const takes = $derived(canEdit && chosen.length === 1 && stepOf(plan, chosen[0]) >= 0 ? chosen[0] : null);

  /** The list as it will be once the host has worked out the last edit. */
  const openFiles = $derived((preview?.openFiles ?? []).map((f) => {
    const put = plan.uncommitted?.find((u) => u.path === f.path);
    return {
      status: f.status, path: f.path, into: put?.into ?? null, parts: put?.parts, diff: put?.diff,
      // It was about an earlier choice.
      problem: f.problem === 'saved-again' && put?.diff !== f.diff ? null : f.problem,
      all: f.all && put?.diff === f.diff && `${put?.parts}` === `${f.parts}`,
    };
  }));

  function putFile(path: string, into: string | null, chosen: Chosen | null = null): void {
    const made = canEdit && !writingNow && putIn(plan, path, into, texts, chosen);
    if (!made) return;
    draft.edit(made);
    // The button that was used goes, and the keys act on the focused commit.
    if (selected) void focusRow(selectedResult ? 'after' : 'before', selectedResult?.hash ?? selected);
  }

  async function chooseFile(hash: string): Promise<void> {
    if (!canEdit) return;
    if (!chosen.includes(hash) || chosen.length > 1) { selected = hash; anchor = null; }
    await tick();
    // Not first one that is in another commit already.
    (root?.querySelector<HTMLElement>('.open-files .put.next') ?? root?.querySelector<HTMLElement>('.open-files .put'))?.focus();
  }

  /** The message being written. It stays open, whatever else is selected, until it is saved or left. */
  let writing = $state<string | null>(null);
  /** A message being written was started from the old one: saving it would undo a joined one. */
  let writingAs = $state('');
  const writingNow = $derived(writing !== null && order.includes(writing) && pieceKey(plan, writing) === writingAs);
  /** Not cleared with `writing`: the text field reads it once more after its last input. */
  let written = $state('');
  let messageField = $state<HTMLTextAreaElement | null>(null);
  const canWrite = (hash: string): boolean => canEdit && leads(plan, hash) && texts.message(hash) !== null;

  async function write(hash: string): Promise<void> {
    if (!canWrite(hash)) return;
    // One at a time: what is written already is not thrown away for another commit.
    if (!writingNow) {
      writing = hash;
      writingAs = pieceKey(plan, hash);
      written = texts.message(hash)!;
    }
    await tick();
    messageField?.focus();
  }

  function stopWriting(): void {
    const hash = writing;
    writing = null;
    if (hash) void focusRow('after', hash);
  }

  function saveMessage(): void {
    if (!writing || !writingNow || !canEdit || !written.trim()) return;
    const hash = writing;
    const original = preview?.rows.find((r) => r.hash === hash)?.message ?? '';
    const next = reword(plan, hash, written, original);
    const name = `New message for ${quoted(hash)}`;
    stopWriting();
    make(next && { name, plan: next }, hash);
  }

  function onMessageKeydown(event: KeyboardEvent): void {
    if (event.key === 'Escape') stopWriting();
    else if (event.key === 'Enter' && (event.ctrlKey || event.metaKey)) saveMessage();
    else return;
    event.preventDefault();
    event.stopPropagation();
  }

  /** The commit being taken apart. It stays, whatever else is selected, until it is split or left. */
  let splitting = $state<string | null>(null);
  let splittingAs = $state('');
  const canSplit = (hash: string): boolean =>
    !!preview?.canSplit && !!preview.draft && order.includes(hash) && stepOf(plan, hash) >= 0;
  const splittingNow = $derived(splitting !== null && canSplit(splitting) && pieceKey(plan, splitting) === splittingAs ? splitting : null);
  let splitChosen = $state.raw<ReadonlySet<string>>(new Set());
  let splitMessage = $state('');
  /** What was chosen there, while the commit it goes into is being chosen. */
  let moving = $state.raw<{ files: ChangedFile[]; changes: ReadonlySet<string> } | null>(null);
  const movingNow = $derived(canEdit && splittingNow ? moving : null);
  // Not to come back with a Redo, when a click on a commit is only meant to look at it.
  $effect(() => { if (!splittingNow) moving = null; });

  async function startSplit(hash: string): Promise<void> {
    if (!canEdit || writingNow || !canSplit(hash)) return;
    // One at a time: what is chosen already is not thrown away for another commit.
    if (!splittingNow || (splittingNow !== hash && !splitChosen.size && !splitMessage.trim())) {
      selected = splitting = hash;
      splittingAs = pieceKey(plan, hash);
      anchor = null;
      splitChosen = new Set();
      splitMessage = '';
      moving = null;
    }
    await toSplit();
  }

  async function toSplit(): Promise<void> {
    await tick();
    root?.querySelector<HTMLElement>('.split')?.focus();
  }

  function pickPlace(files: ChangedFile[], changes: ReadonlySet<string>): void {
    if (!canEdit || !splittingNow) return;
    folding = null;
    moving = { files, changes };
    void focusRow('after', resultWith(splittingNow)?.hash ?? splittingNow);
  }

  function moveTo(target: string): void {
    const made = movingNow && moveInto(plan, splittingNow!, movingNow.files, movingNow.changes, target);
    // The commit they are in, or one that is dropped: still choosing.
    if (!made) return;
    const [from, into] = [quoted(splittingNow!), quoted(plan.steps[stepOf(plan, target)][0])];
    const name = `Moved ${count(movingNow!.changes.size, 'change')} from ${from} into ${from === into ? 'another part of it' : into}`;
    splitting = moving = null;
    make({ name, plan: made.plan }, made.into);
  }

  function stopSplit(): void {
    const hash = splitting;
    splitting = moving = null;
    if (hash) void focusRow(resultWith(hash) ? 'after' : 'before', resultWith(hash)?.hash ?? hash);
  }

  function split(files: ChangedFile[], changes: ReadonlySet<string>, message: string): void {
    const made = splitting !== null && canEdit && splitOff(plan, splitting, files, changes, message);
    if (!made) return;
    const name = `Split ${quoted(splitting!)}`;
    splitting = null;
    make({ name, plan: made.plan }, made.made);
  }

  /** The commits to fold into another one, oldest first, while that other one is being chosen. */
  let folding = $state.raw<string[] | null>(null);
  const picking = $derived(folding && canEdit && folding.every((h) => leads(plan, h)) ? folding : null);

  /** The next commit that is chosen is where something goes, so nothing else can be done to one. */
  const choosing = $derived(!!picking || !!movingNow);

  function pickTarget(hash: string): void {
    folding = targets(hash);
    void focusRow('after', hash);
  }

  function stopPicking(): void {
    if (movingNow) { moving = null; void toSplit(); return; }
    // Back to where the choosing began, which need not be the selected commit.
    const hash = selected && folding?.includes(selected) ? selected : folding?.[0];
    folding = null;
    if (hash) void focusRow('after', hash);
  }

  function goesInto(target: string): void {
    // It is not in the result, and a commit with only its title would be. Still choosing.
    if (preview?.rows.find((r) => r.hash === target)?.outcome === 'already-there') return;
    if (movingNow) { moveTo(target); return; }
    const made = picking && foldAllInto(plan, picking, target, texts);
    // One of them, or one that is dropped: still choosing.
    if (!made) return;
    folding = null;
    make(made, target);
  }

  /** The dragged commits, oldest first; `index` is where they would be among the other lines on the right. */
  let drag = $state.raw<{ hashes: string[]; index: number } | null>(null);
  let endDrag: (() => void) | null = null;
  onDestroy(() => endDrag?.());

  const others = (hashes: string[]) => columns?.after.filter((r) => !hashes.includes(r.hash)) ?? [];
  const topOf = (hashes: string[]): number => columns?.after.findIndex((r) => hashes.includes(r.hash)) ?? -1;
  /** In px from the top of the rows: the middle of the gap they would go in. */
  const dropLine = $derived.by(() => {
    if (!drag) return null;
    const from = topOf(drag.hashes);
    const lines = (columns?.after.length ?? 0) - others(drag.hashes).length;
    return from < 0 || from === drag.index ? null : (drag.index + (drag.index > from ? lines : 0)) * (ROW + GAP) - GAP / 2;
  });

  function press(event: PointerEvent, hash: string): void {
    if (!canEdit || choosing) return;
    endDrag?.();
    const el = event.currentTarget as HTMLElement;
    // The list, not the row: a refresh can take the row away while it is dragged.
    const list = el.parentElement!;
    const hashes = targets(hash);
    endDrag = startPointerDrag(event, {
      el,
      // The row is a button itself, and has no control inside.
      ignore: '',
      onStart: () => { drag = { hashes, index: topOf(hashes) }; },
      onMove: (e) => {
        const rows = [...list.querySelectorAll<HTMLElement>('[data-hash]')].filter((r) => !hashes.includes(r.dataset.hash!));
        const middles = rows.map((r) => {
          const box = r.getBoundingClientRect();
          return box.top + box.height / 2;
        });
        drag = { hashes, index: dropIndex(middles, e.clientY) };
      },
      onEnd: (commit) => {
        const to = drag?.index ?? -1;
        drag = null;
        endDrag = null;
        if (commit && to >= 0 && to !== topOf(hashes)) make(moveAllAfter(plan, hashes, others(hashes)[to]?.hash ?? null, texts), hash, true);
      },
    });
  }

  const rowOf = (side: string, hash: string) => root?.querySelector<HTMLElement>(`[data-side="${side}"][data-hash="${hash}"]`);

  /** A moved row is a moved element, which loses the focus. */
  async function focusRow(side: string, hash: string): Promise<void> {
    await tick();
    if (side === 'before' && folded) {
      // It is only in the list of now: that shows by itself where the two differ.
      choice = null;
      await tick();
      if (folded) [side, hash] = ['after', resultWith(hash)?.hash ?? hash];
    }
    const row = rowOf(side, hash);
    row?.focus();
    row?.scrollIntoView?.({ block: 'nearest' });
  }

  /** The button that was used is in the part that goes: the other one takes its focus. */
  async function compare(on: boolean): Promise<void> {
    const pressed = !!document.activeElement?.closest('.head button') && root?.contains(document.activeElement);
    choice = { of: subject, on };
    await tick();
    if (pressed) root?.querySelector<HTMLElement>('.head button')?.focus();
  }

  function onKeydown(event: KeyboardEvent): void {
    if (event.defaultPrevented || !(event.target instanceof Element) || event.target.matches('input, textarea')) return;
    const handled = keyed(event, event.target.closest<HTMLElement>('[data-side]'));
    if (!handled) return;
    event.preventDefault();
    event.stopPropagation();
  }

  function keyed(event: KeyboardEvent, row: HTMLElement | null): boolean {
    const key = event.key.toLowerCase();
    if ((event.ctrlKey || event.metaKey) && !event.altKey && (key === 'z' || (key === 'y' && !event.shiftKey))) {
      if (!connected || !preview?.draft) return false;
      draft.go(key === 'y' || event.shiftKey ? 1 : -1);
      return true;
    }
    if (choosing && event.key === 'Escape') { stopPicking(); return true; }
    const plain = !event.ctrlKey && !event.metaKey && !event.altKey;
    if (all && plain && event.key === '/') { finding = true; return true; }
    if (all && plain && !event.shiftKey && key === 'b') { peek(row); return true; }
    if (all && plain && event.shiftKey && key === 'b') {
      if (!event.repeat && !peeking) void compare(folded);
      return true;
    }
    if (plain && key === 'a' && !choosing && suggestions.length) {
      if (event.shiftKey) take(null);
      else root?.querySelector<HTMLElement>('.suggestions button')?.focus();
      return true;
    }
    if (!row) return false;
    const { hash, side } = row.dataset;
    if (!hash || !side) return false;
    const by = key === 'j' || event.key === 'ArrowDown' ? 1 : key === 'k' || event.key === 'ArrowUp' ? -1 : 0;
    if (plain && by) { step(side, hash, by, event.shiftKey); return true; }
    // A line of several commits is only passed or opened.
    if (row.classList.contains('run')) return false;
    if (choosing && plain && event.key === 'Enter') { goesInto(hash); return true; }
    if (!choosing && plain && key === 'r' && !event.shiftKey) { void write(hash); return true; }
    if (!choosing && plain && key === 'u' && !event.shiftKey) { void chooseFile(hash); return true; }
    if (!choosing && plain && (key === 'x' || key === 'm') && !event.shiftKey) { void startSplit(hash); return true; }
    if (!choosing && plain && key === 'f' && event.shiftKey) {
      if (canEdit && leads(plan, hash)) pickTarget(hash);
      return true;
    }
    const action = choosing ? null : actionForKey(event);
    // Taken even where there is nothing to do, so the page does not scroll at the end of the list.
    if (action) act(action, hash, true);
    return action !== null;
  }

  /** To the next line of the same side; `more` keeps what is selected and adds that commit, on the right side. */
  function step(side: string, hash: string, by: 1 | -1, more: boolean): void {
    const list: ({ hash: string } | Run)[] = (side === 'after' ? columns?.after : columns?.before) ?? [];
    const here = list.findIndex((r) => r.hash === hash);
    const next = list[here + by];
    if (!next) return;
    let to = next.hash;
    if (more && side === 'after' && !choosing && !isRun(list[here])) {
      if (isRun(next)) {
        opened = new Set([...opened, ...next.hashes]);
        if (by < 0) to = next.hashes.at(-1)!;
      }
      extend(hash, to);
    } else if (!choosing && !isRun(next)) {
      selected = to;
      anchor = null;
    }
    void focusRow(side, to);
  }

  /** The row the keys were on when B was pressed. */
  let peekedFrom: { side: string; hash: string } | null = null;

  function peek(row: HTMLElement | null): void {
    if (peeking) return;
    const { side, hash } = row?.dataset ?? {};
    peekedFrom = side && hash ? { side, hash } : null;
    peeking = true;
    // Moved rows lose the focus, and the repeated key would go to the page.
    if (peekedFrom) void focusRow(peekedFrom.side, peekedFrom.hash);
  }

  function endPeek(event: Event): void {
    if (!peeking || (event instanceof KeyboardEvent && event.key.toLowerCase() !== 'b')) return;
    peeking = false;
    if (peekedFrom) void focusRow(peekedFrom.side, peekedFrom.hash);
  }

  let finding = $state(false);
  let query = $state('');
  const found = $derived(finding && preview ? findCommits(preview, texts, query) : []);
  const foundAt = $derived(selected === null ? -1 : found.indexOf(selected));

  /** Selected and in view, while the text field keeps the focus. */
  async function show(hash: string | undefined): Promise<void> {
    if (!hash) return;
    selected = hash;
    anchor = null;
    // One that is left out is only in the list of now.
    if (folded && !resultWith(hash)) choice = null;
    await tick();
    rowOf(resultWith(hash) ? 'after' : 'before', resultWith(hash)?.hash ?? hash)?.scrollIntoView?.({ block: 'nearest' });
  }

  function stepFound(by: 1 | -1): void {
    const next = foundAt < 0 ? (by > 0 ? 0 : found.length - 1) : (foundAt + by + found.length) % found.length;
    void show(found[next]);
  }

  function stopFinding(): void {
    finding = false;
    query = '';
    const result = resultWith(selected);
    if (selected) void focusRow(result ? 'after' : 'before', result?.hash ?? selected);
  }

  function keepMine(): void {
    const mine = draft.refused?.mine;
    if (mine) draft.edit(mine);
  }

  function path(from: number, to: number): string {
    const [a, b] = [rowMiddle(from), rowMiddle(to)];
    return `M0 ${a} C50 ${a} 50 ${b} 100 ${b}`;
  }
</script>

{#snippet known(row: HistoryRow)}
  <code>{row.hash.slice(0, 7)}</code>
  {#if row.onRemote}<span>pushed</span>{/if}
  {#each row.branches as name}<span class="chip">{name}</span>{/each}
{/snippet}

{#snippet beforeRow(row: HistoryRow)}
  {@const fate = preview && !peeking ? fateText(preview, plan, row) : null}
  <button
    type="button"
    class="commit"
    class:selected={marked.has(row.hash)}
    class:left-out={fate !== null}
    data-side="before"
    data-hash={row.hash}
    aria-pressed={marked.has(row.hash)}
    title={row.subject}
    onclick={(e) => select(e, row.hash)}
  >
    <span class="subject">{row.subject}</span>
    <span class="meta">
      {@render known(row)}
      {#if partText(plan, row.hash)}<span>{partText(plan, row.hash)}</span>{/if}
      {#if fate}<span class="fate">{fate}</span>{/if}
    </span>
  </button>
{/snippet}

{#snippet afterRow(row: ResultRow)}
  {@const mark = markOf(row)}
  {@const isSelected = row.sources.some((s) => marked.has(s.hash))}
  <button
    type="button"
    class="commit {row.outcome}"
    class:selected={isSelected}
    class:dragged={drag?.hashes.includes(row.hash) || picking?.includes(row.hash) || (movingNow && row.sources.some((s) => s.hash === splittingNow))}
    data-side="after"
    data-hash={row.hash}
    aria-pressed={isSelected}
    title={row.subject}
    onpointerdown={(e) => press(e, row.hash)}
    onclick={(e) => select(e, selected && row.sources.some((s) => s.hash === selected) ? selected : row.hash)}
  >
    <span class="subject">{row.subject}</span>
    <span class="meta">
      {#if row.sources.length > 1}<span>{row.sources.length - 1} folded in</span>{/if}
      {#if partText(plan, row.hash)}<span>{partText(plan, row.hash)}</span>{/if}
      {#if row.reworded}<span>new message</span>{/if}
      {#if mark}<span class="mark {mark}">{markText(mark, tester.resultOf(row))}</span>{/if}
      <span class="outcome">{outcomeText(row, base, whoseAnswers(preview))}</span>
      {#if folded}{#each row.sources as source (source.hash)}{@render known(source)}{/each}{/if}
    </span>
  </button>
{/snippet}

{#snippet runLine(run: Run, side: 'before' | 'after')}
  {@const within = run.hashes.some((h) => marked.has(h))}
  <button
    type="button"
    class="commit run {side === 'after' ? run.outcome : ''}"
    class:selected={within}
    class:dragged={side === 'after' && (drag?.hashes.includes(run.hash) || picking?.includes(run.hash))}
    data-side={side}
    data-hash={run.hash}
    aria-expanded="false"
    title="Show these commits"
    onclick={() => openRun(run, side)}
  >
    <span class="subject">{count(run.hashes.length, 'commit')}</span>
    <span class="meta">
      {#if side === 'after'}<span class="outcome">{outcomeText({ ...run, conflictFiles: [] }, base, whoseAnswers(preview))}</span>{/if}
      {#if side === 'before' || folded}<span class="fate">from “{short(run.oldest)}” to “{short(run.newest)}”</span>{/if}
    </span>
  </button>
{/snippet}

{#snippet action(kind: Action, text: string, keys: string | null)}
  <button
    type="button"
    disabled={!selected || !editFor(kind, selected)}
    title={keys ? `${text} (${keys})` : text}
    onclick={() => selected && act(kind, selected, false)}
  >{text}</button>
{/snippet}

{#snippet splitButton(hash: string)}
  {#if preview?.canSplit}
    <button type="button" title="Split… (X)" disabled={!canEdit || writingNow || !canSplit(hash)} onclick={() => void startSplit(hash)}>Split…</button>
  {/if}
{/snippet}

{#snippet changes(hash: string)}
  {@render action('up', 'Move up', 'Alt+K')}
  {@render action('down', 'Move down', 'Alt+J')}
  {@render action('fold', 'Fold into the one below', 'F')}
  {@render action('squash', 'Fold and join messages', 'S')}
  <button type="button" title="Fold into… (Shift+F)" disabled={!canEdit || plan.steps.length <= chosen.length} onclick={() => pickTarget(hash)}>Fold into…</button>
  {#if chosen.length === 1}
    <button type="button" title="Edit message (R)" disabled={!canWrite(hash)} onclick={() => void write(hash)}>Edit message</button>
    {@render splitButton(hash)}
  {/if}
  {@render action('drop', 'Drop', 'D')}
{/snippet}

<svelte:window onkeyup={endPeek} onblur={endPeek} />

<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<div
  class="git-history"
  role="region"
  aria-label="Rebase preview"
  bind:this={root}
  onkeydown={onKeydown}
  style:--row="{ROW}px"
  style:--gap="{GAP}px"
>
  <form class="base" onsubmit={submitBase}>
    <span class="where">
      Put {#if preview?.branch}<code>{preview.branch}</code>{:else}my commits{/if} on
      {#if preview?.onto}{#if inPlace(preview)}{base}{:else}<code>{base}</code>{/if}{/if}
    </span>
    <input
      type="text"
      list={listId}
      bind:value={typed}
      placeholder="another branch, tag or commit"
      aria-label="Put my commits on another branch, tag or commit"
      disabled={!connected}
      onfocus={loadBranchNames}
    />
    <datalist id={listId}>{#each branchNames as name}<option value={name}></option>{/each}</datalist>
    <button type="submit" disabled={!connected || loading || !typed.trim()}>Preview</button>
    {#if preview?.draft && preview.mergeBase && !inPlace(preview) && preview.newOnBase > 0}
      <button
        type="button"
        disabled={!connected || loading}
        title="Edit your commits on the base they have now"
        onclick={() => { typed = ''; void load(preview.mergeBase); }}
      >Where it started</button>
    {/if}
    {#if wanted !== null}
      <button type="button" disabled={!connected || loading} onclick={() => { typed = ''; void load(null); }}>Main branch</button>
    {/if}
    {#if all && all.before.length > 8}
      <button type="button" title="Find a commit (/)" onclick={() => (finding = true)}>Find</button>
    {/if}
    <span class="updating" aria-live="polite">{loading || draft.updating ? 'Working it out…' : ''}</span>
  </form>

  {#if pending && preview}
    <div class="problem" role="status">
      {!connected ? 'Reconnect this panel to see' : failed ? 'Could not load' : 'Waiting for'} the rebase onto <strong>{wanted ?? 'the main branch'}</strong>. Below is the preview from before.
    </div>
  {/if}
  {#if loadError ?? draft.error}
    <div class="problem refused" role="alert">
      <span>{loadError ?? draft.error}</span>
      {#if draft.unsaved}
        <button type="button" disabled={!canEdit || loading} onclick={() => draft.unsaved && draft.edit(draft.unsaved)}>Try again</button>
      {/if}
    </div>
  {/if}
  {#if draft.refused}
    <div class="problem refused" role="alert">
      <span>This draft was changed in another window first. You see that version now.</span>
      {#if draft.refused.mine}
        <button type="button" disabled={!connected || loading || pending || !draft.editable} onclick={keepMine}>Use mine instead</button>
      {/if}
      <button type="button" onclick={() => (draft.refused = null)}>Keep this one</button>
    </div>
  {/if}

  {#if preview?.unfinished}<HistoryUnfinished unfinished={preview.unfinished} />{/if}
  {#if preview?.proposal}
    <HistoryProposal
      proposal={preview.proposal}
      {preview}
      disabled={!connected || loading || pending || draft.updating}
      subject={(hash) => texts.subject(hash)}
      onLook={() => void look(preview.proposal!.id)}
      onBack={() => void load(wanted)}
      onSettle={(take) => void settle(take)}
      onSelect={(hash) => { selected = order.find((h) => h === hash || commitOf(h) === hash) ?? hash; anchor = null; }}
    />
  {/if}
  <HistoryTestRuns {tester} {connected} branch={preview?.branch ?? null} shown={canTest} />
  {#if !preview}
    <div class="empty">{!connected ? 'Reconnect this panel to see the result.' : failed ? 'Could not work out the result.' : 'Working out the result…'}</div>
  {:else if preview.refusal}
    <div class="problem refused" role="status">
      <span>{refusalText(preview)}</span>
      {#if preview.refusal === 'cannot-split' && preview.draft && draft.at > 0}
        <button type="button" disabled={!connected} onclick={() => draft.go(-1)}>Undo</button>
      {/if}
    </div>
  {:else}
    <h3>{title(preview, plan)}</h3>
    {#if hasColumns(preview)}
      <div class="bar" class:updating={draft.updating}>
        {#each barCells(preview) as cell (cell.id)}
          <div class="cell {cell.tone}" data-cell={cell.id}>
            <span class="label">{cell.label}</span>
            <span class="value">{cell.value}</span>
            {#if cell.id === 'files' && preview.fileCount > 0}
              <button type="button" aria-expanded={filesOpen} aria-label="{filesOpen ? 'Hide' : 'See'} the final files" onclick={() => (filesOpen = !filesOpen)}>{filesOpen ? 'Hide' : 'See'}</button>
            {:else if cell.id === 'uncommitted' && preview.draft && openFiles.length}
              <button type="button" class="jump" aria-label="See the files that are not committed" onclick={() => root?.querySelector('.open-files')?.scrollIntoView?.({ block: 'nearest' })}>See</button>
            {/if}
          </div>
        {/each}
      </div>
      {#if result && (preview.draft || preview.proposal?.shown)}
        <!-- Kept while a proposal is looked at: it has what Apply answered, and the way back. -->
        <div hidden={!preview.draft}>
        <HistoryApply
          {preview}
          {client}
          {connected}
          after={result.after.length}
          busy={loading || pending || draft.updating}
          writing={writingNow}
          tested={showsTests ? tester.verdict : null}
          onSettled={(applied) => { if (applied) ticked.clear(); void load(wanted); }}
        />
        </div>
      {/if}
      {#if preview.draft}
        <HistoryPush
          {preview}
          {pusher}
          {client}
          {connected}
          busy={loading || pending || draft.updating || writingNow}
          onSettled={() => void load(wanted, looking)}
        />
      {/if}
      {#if !preview.draft}
        <p class="note">Preview only: nothing has been changed.</p>
      {/if}
      {#if preview.draft?.gone}
        <p class="note">{count(preview.draft.gone, 'commit')} of this draft {preview.draft.gone === 1 ? 'is' : 'are'} no longer on your branch.</p>
      {/if}

      {#if filesOpen && preview.files}
        <ul class="files">
          {#each preview.files as file (file.path)}<li><span class="status">{fileStatus(file.status)}</span> <code>{file.path}</code></li>{/each}
          {#if preview.fileCount > preview.files.length}<li>and {count(preview.fileCount - preview.files.length, 'more file')}</li>{/if}
        </ul>
      {/if}

      {#if preview.draft && draft.names.length}
        <div class="versions" role="group" aria-label="Versions of this draft">
          <button type="button" title="Undo (Ctrl+Z)" disabled={!connected || draft.at === 0} onclick={() => draft.go(-1)}>Undo</button>
          <button type="button" title="Redo (Ctrl+Shift+Z)" disabled={!connected || draft.at === draft.names.length} onclick={() => draft.go(1)}>Redo</button>
          <ol>
            {#each ['As it is now', ...draft.names] as name, i}
              <li>
                <button
                  type="button"
                  class="version"
                  class:undone={i > draft.at}
                  aria-current={i === draft.at ? 'step' : undefined}
                  title={name}
                  disabled={!connected}
                  onclick={() => draft.goTo(i)}
                >{name}</button>
              </li>
            {/each}
          </ol>
        </div>
      {/if}

      <div class="work" class:beside>
      <div class="about">
      {#if suggestions.length}
        <section class="suggestions" aria-labelledby="{listId}-suggestions">
          <h4 id="{listId}-suggestions">Suggested clean-up</h4>
          <ul>
            {#each allSuggestions ? suggestions : suggestions.slice(0, 3) as one (one.hash + one.text)}
              <li>
                <button type="button" title="A goes to the first suggestion" disabled={!canEdit || writingNow} aria-label="Put in the draft: {one.text}" onclick={() => take(one)}>Put in the draft</button>
                <span>{one.text}. <span class="why">{one.reason}</span></span>
              </li>
            {/each}
          </ul>
          {#if suggestions.length > 3 || (folds && folds.count > 1)}
            <div class="actions">
              {#if folds && folds.count > 1}
                <button type="button" title="Put all folds in the draft (Shift+A)" disabled={!canEdit || writingNow} onclick={() => take(null)}>Put all {folds.count} folds in the draft</button>
              {/if}
              {#if suggestions.length > 3}
                <button type="button" aria-expanded={allSuggestions} onclick={() => (allSuggestions = !allSuggestions)}>{allSuggestions ? 'Show fewer' : `Show all ${suggestions.length}`}</button>
              {/if}
            </div>
          {/if}
        </section>
      {/if}

      {#if writing && writingNow}
        <form class="detail" onsubmit={(e) => { e.preventDefault(); saveMessage(); }}>
          <label for="{listId}-message">Message of {quoted(writing)}</label>
          <textarea
            id="{listId}-message"
            bind:this={messageField}
            bind:value={written}
            rows="6"
            maxlength="65536"
            spellcheck="true"
            onkeydown={onMessageKeydown}
          ></textarea>
          <div class="actions">
            <button type="submit" title="Save message (Ctrl+Enter)" disabled={!canEdit || !written.trim()}>Save message</button>
            <button type="button" title="Cancel (Escape)" onclick={stopWriting}>Cancel</button>
          </div>
        </form>
      {/if}

      {#if splittingNow}
        {#key splittingNow}
          <div hidden={peeking || !!movingNow}>
            <HistorySplit
              {client}
              {plan}
              name={splittingNow}
              subject={quoted(splittingNow)}
              disabled={!canEdit || writingNow}
              bind:chosen={splitChosen}
              bind:message={splitMessage}
              onSplit={split}
              onMove={pickPlace}
              onClose={stopSplit}
            />
          </div>
        {/key}
      {/if}

      {#if movingNow}
        <div class="detail" role="status">
          <span>Move {count(movingNow.changes.size, 'change')} from {quoted(splittingNow!)} into which commit? Click it, or go to it with J and K and press Enter. It keeps its own message.</span>
          <div class="actions"><button type="button" title="Back to the changes (Escape)" onclick={stopPicking}>Back</button></div>
        </div>
      {:else if picking}
        <div class="detail" role="status">
          <span>Fold {picking.length > 1 ? `these ${picking.length} commits` : quoted(picking[0])} into which commit? Click it, or go to it with J and K and press Enter. It keeps its own message.</span>
          <div class="actions"><button type="button" title="Cancel (Escape)" onclick={stopPicking}>Cancel</button></div>
        </div>
      {:else if chosen.length > 1}
        <div class="detail">
          <strong>{count(chosen.length, 'commit')} selected</strong>
          <span>From {quoted(chosen[0])} to {quoted(chosen[chosen.length - 1])}</span>
          {#if preview.draft && selected}
            <div class="actions" role="group" aria-label="Change these commits">{@render changes(selected)}</div>
          {/if}
        </div>
      {:else if selectedRow}
        {@const fate = fateText(preview, plan, selectedRow)}
        <div class="detail">
          <strong>{texts.subject(selectedRow.hash)}</strong>
          <span>
            {selectedRow.author}, <code>{selectedRow.hash.slice(0, 7)}</code>:
            {fate ?? outcomeText(selectedResult ?? selectedRow, base, whoseAnswers(preview))}
          </span>
          {#if texts.message(selectedRow.hash)?.includes('\n')}<pre>{texts.message(selectedRow.hash)}</pre>{/if}
          {#if selectedResult?.conflictFiles.length}
            <ul>{#each selectedResult.conflictFiles as file}<li><code>{file}</code></li>{/each}</ul>
          {/if}
          {#if !draft.updating}
            <!-- A commit that its answer left nothing of has no line on the right. -->
            {#each selectedResult?.sources ?? [selectedRow] as source (source.hash)}
              {#each source.questions as question (keyOf(question))}
                <HistoryQuestion
                  {question} subject={source.subject} disabled={!canEdit} typed={typing.get(keyOf(question))}
                  onType={(text) => (text === null ? typing.delete(keyOf(question)) : typing.set(keyOf(question), text))}
                  canRemember={preview.canRemember} ticked={ticked.get(keyOf(question))}
                  onTick={(on) => ticked.set(keyOf(question), on)}
                  onAnswer={(take, text, remember) => answerQuestion(question, take, text, remember)}
                />
              {/each}
              {#each source.answered as given (keyOf(given))}
                <div class="actions">
                  <span>
                    {#if given.rememberedAt}
                      The conflict in <code>{given.path}</code> is answered as on {dateText(Date.parse(given.rememberedAt))}.
                    {:else if preview.proposal?.shown}
                      The proposal answers the conflict in <code>{given.path}</code>{given.take === 'below' ? ' with the file as it was before this commit' : given.take === 'commit' ? ' with the file of this commit' : ', with this text:'}
                      {#if given.take === 'text'}<pre>{answerTexts.get(keyOf(given))}</pre>{/if}
                    {:else}
                      You answered the conflict in <code>{given.path}</code>.{given.remember ? ' Apply remembers the answer.' : given.remember === false ? ' Apply forgets the earlier answer.' : ''}
                    {/if}
                  </span>
                  {#if preview.draft}
                    <button type="button" disabled={!canEdit} onclick={() => askAgain(given)}>{given.rememberedAt ? 'Change' : 'Ask again'}</button>
                  {/if}
                </div>
              {/each}
            {/each}
          {/if}
          {#if selectedResult && selectedResult.sources.length > 1 && leads(plan, selectedRow.hash)}
            <span>Folded in: {selectedResult.sources.slice(1).map((s) => s.subject).join(', ')}</span>
          {/if}
          {#if showsTests && selectedResult}
            {@const tested = tester.resultOf(selectedResult)}
            {#if tester.markOf(selectedResult) === 'testing'}
              <span>Being tested now.</span>
            {:else if tested}
              <span>Test of {stamp(tested.at)}: {markText(tester.markOf(selectedResult) ?? 'none', tested)}</span>
              {#if tested.outcome.outcome !== 'passed' && tested.tail}<pre>{tested.tail}</pre>{/if}
            {/if}
          {/if}
          {#if preview.draft}
            <div class="actions" role="group" aria-label="Change this commit">
              {#if leads(plan, selectedRow.hash)}
                {@render changes(selectedRow.hash)}
              {:else}
                {@render action('back', plan.dropped.includes(selectedRow.hash) ? 'Put back' : 'Take out again', null)}
                {#if !plan.dropped.includes(selectedRow.hash)}{@render splitButton(selectedRow.hash)}{/if}
              {/if}
            </div>
          {/if}
        </div>
      {:else if preview.draft}
        <p class="note">Choose a commit to change it, or drag it to move it.</p>
      {/if}

      </div>
      <div class="list">
      {#if finding}
        <HistoryFind
          {query}
          at={foundAt}
          count={found.length}
          onQuery={(next) => { query = next; void show(found[0]); }}
          onStep={stepFound}
          onClose={stopFinding}
        />
      {/if}

      {#if columns}
        <div class="columns" class:folded>
          {#if !folded}
          <section aria-label="Your branch now">
            <div class="head"><h4>Your branch now</h4><button type="button" title="Hide your branch as it is now (Shift+B)" onclick={() => void compare(false)}>Hide</button></div>
            <div class="rows">
              {#each columns.before as row (row.hash)}{#if isRun(row)}{@render runLine(row, 'before')}{:else}{@render beforeRow(row)}{/if}{/each}
              <div class="ground">Where your branch started</div>
            </div>
          </section>
          <svg
            aria-hidden="true"
            viewBox="0 0 100 {columns.before.length * (ROW + GAP)}"
            preserveAspectRatio="none"
            style:height="{columns.before.length * (ROW + GAP)}px"
          >
            {#each columns.joins as join (join.hash)}
              <path d={path(join.from, join.to)} class={join.outcome} class:selected={marked.has(join.hash)} vector-effect="non-scaling-stroke" />
            {/each}
          </svg>
          {/if}
          <section aria-label={rightTitle}>
            <div class="head">
              <h4>{rightTitle}</h4>
              {#if folded && leftOut > 0 && !peeking}<span class="left">{count(leftOut, 'commit')} left out</span>{/if}
              {#if folded}<button type="button" title="Show your branch as it is now beside it (Shift+B)" onclick={() => void compare(true)}>Compare with your branch now</button>{/if}
            </div>
            <div class="rows">
              {#each columns.after as row (row.hash)}{#if isRun(row)}{@render runLine(row, 'after')}{:else}{@render afterRow(row)}{/if}{/each}
              {#if dropLine !== null}<div class="drop-line" style:top="{dropLine}px"></div>{/if}
              <div class="ground">{preview.newOnBase && !peeking ? `${count(preview.newOnBase, 'new commit')} from ${base}` : 'Where your branch started'}</div>
            </div>
          </section>
        </div>
      {/if}
      </div>
      <div class="extras">
      {#if preview.draft && openFiles.length}
        <div class="open-files" hidden={peeking}>
          <HistoryOpenFiles
            {client}
            canChoose={preview.canPutParts}
            files={openFiles}
            total={preview.changedFiles + preview.untrackedFiles}
            target={takes}
            subject={(hash) => (plan.dropped.includes(hash) ? null : short(texts.subject(hash)))}
            disabled={!canEdit || writingNow}
            onPut={putFile}
          />
        </div>
      {/if}
      {#if canTest}
        <HistoryTest {tester} {connected} busy={loading || pending || draft.updating} />
      {/if}
      </div>
      </div>
    {/if}
  {/if}
</div>

<style>
  .git-history {
    padding: 8px 10px;
    font-size: calc(12 * var(--px));
    color: var(--text-primary);
    overflow: auto;
    container-type: inline-size;
  }
  .base { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
  input {
    flex: 0 1 220px;
    min-width: 0;
    background: var(--surface-base);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    padding: 2px 6px;
  }
  textarea {
    box-sizing: border-box;
    width: 100%;
    background: var(--surface-base);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    font-family: var(--font-mono);
    padding: 4px 6px;
    resize: vertical;
  }
  .base button, .cell button, .head button, .actions button, .versions button, .refused button, .suggestions button {
    background: var(--surface-raised);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    padding: 1px 8px;
    cursor: pointer;
  }
  button:disabled { opacity: 0.5; cursor: default; }
  button:focus-visible, input:focus-visible, textarea:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  .updating, .empty, .meta, .label, .note, h4, .ground { color: var(--text-muted); }
  .empty { padding: 16px 0; }
  .problem { margin-top: 8px; padding: 6px 8px; border: 1px solid var(--intent-warning); border-radius: 4px; }
  h3 { margin: 10px 0 6px; font-size: calc(14 * var(--px)); }
  h4 { margin: 0 0 6px; font-size: calc(11 * var(--px)); }
  .bar { display: flex; flex-wrap: wrap; align-items: baseline; gap: 4px 18px; margin-bottom: 8px; }
  .bar.updating { opacity: 0.5; }
  .refused, .actions { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
  .actions { margin-top: 4px; }
  .suggestions { margin-bottom: 10px; padding: 6px 8px; border: 1px solid var(--border); border-radius: 4px; }
  .suggestions h4 { margin: 0 0 4px; font: inherit; font-weight: 600; }
  .suggestions ul { display: grid; gap: 4px; margin: 0; padding: 0; list-style: none; }
  .suggestions li { display: flex; align-items: baseline; gap: 8px; }
  .suggestions li button { flex: none; }
  .suggestions li > span { min-width: 0; overflow-wrap: anywhere; }
  .suggestions .why { color: var(--text-muted); }
  .suggestions .actions { margin-top: 6px; }
  .versions { display: flex; align-items: center; gap: 6px; margin-bottom: 10px; }
  .versions ol { display: flex; gap: 4px; min-width: 0; margin: 0; padding: 2px; overflow-x: auto; list-style: none; }
  .versions .version { max-width: 220px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .versions .version[aria-current] { background: var(--surface-selected); border-color: var(--intent-info); }
  .versions .undone { color: var(--text-muted); border-style: dashed; }
  .cell { display: flex; align-items: baseline; gap: 6px; }
  .cell.warn .value { color: var(--intent-warning); }
  .cell.good .value { color: var(--intent-success); }
  .note { margin: 6px 0 10px; }
  .files, .detail ul { margin: 0 0 10px; padding-left: 16px; max-height: 180px; overflow: auto; }
  .files .status { display: inline-block; min-width: 60px; color: var(--text-muted); }
  .detail { display: grid; gap: 2px; margin-bottom: 10px; padding: 6px 8px; background: var(--surface-raised); border-radius: 4px; }
  .extras { margin-top: 10px; }
  /* The commits come before what is about the files beside them, also for the keys and a screen reader. */
  @container (min-width: 760px) {
    .work.beside { display: grid; grid-template: "about list" auto "extras list" 1fr / minmax(0, 1fr) minmax(0, 1fr); column-gap: 24px; }
    .beside .about { grid-area: about; }
    .beside .list { grid-area: list; }
    .beside .extras { grid-area: extras; margin-top: 0; }
    /* They are on screen. */
    .git-history:has(.beside) .jump { display: none; }
  }
  .head { display: flex; align-items: baseline; gap: 8px; height: calc(20 * var(--px)); }
  .head h4 { min-width: 0; margin: 0; overflow: hidden; text-overflow: ellipsis; }
  .head h4, .head button, .left { white-space: nowrap; }
  .left { flex: none; color: var(--intent-warning); font-size: calc(11 * var(--px)); }
  .head button { flex: none; margin-left: auto; padding: 0 6px; font-size: calc(11 * var(--px)); }
  .columns.folded { grid-template-columns: minmax(0, 1fr); }
  .rows { margin-top: 4px; }
  .columns { display: grid; grid-template-columns: minmax(0, 1fr) 48px minmax(0, 1fr); align-items: end; }
  /* The columns differ in length, so they are read, and joined, from the top. */
  .columns > * { align-self: start; }
  svg { width: 100%; margin-top: calc(20 * var(--px) + 4px); }
  h4 { line-height: 1.4; }
  .detail pre { margin: 4px 0; max-height: 120px; overflow: auto; white-space: pre-wrap; font-family: var(--font-mono); }
  .rows { position: relative; display: grid; gap: var(--gap); }
  .drop-line { position: absolute; left: 0; right: 0; height: 2px; margin-top: -1px; background: var(--intent-info); pointer-events: none; }
  .commit, .ground { box-sizing: border-box; height: var(--row); border-radius: 4px; padding: 4px 8px; min-width: 0; overflow: hidden; }
  .commit {
    display: grid;
    align-content: center;
    gap: 2px;
    width: 100%;
    text-align: left;
    background: var(--surface-raised);
    color: inherit;
    border: 1px solid var(--border);
    font: inherit;
    cursor: pointer;
  }
  .commit.run { background: transparent; border-style: dashed; }
  .commit.dragged { opacity: 0.5; }
  .commit.selected { background: var(--surface-selected); border-color: var(--intent-info); }
  .commit.conflict { border-color: var(--intent-warning); }
  .commit.conflict .outcome { color: var(--intent-warning); }
  .commit.unknown, .commit.updating, .ground { border-style: dashed; }
  .commit.left-out .subject { text-decoration: line-through; }
  .ground { display: flex; align-items: center; border: 1px dashed var(--border); }
  .subject, .meta { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .subject { font-weight: 600; }
  .meta { display: flex; gap: 8px; font-size: calc(11 * var(--px)); }
  .meta .outcome, .meta .fate { overflow: hidden; text-overflow: ellipsis; }
  .mark.passed { color: var(--intent-success); }
  .mark.failed, .mark.not-run, .mark.unclear { color: var(--intent-warning); font-weight: 600; }
  .chip { border: 1px solid var(--border-strong); border-radius: 8px; padding: 0 6px; }
  path { fill: none; stroke: var(--border-strong); stroke-width: 1.5; }
  path.conflict { stroke: var(--intent-warning); }
  path.unknown, path.updating { stroke-dasharray: 4 4; }
  path.selected { stroke: var(--intent-info); stroke-width: 2.5; }
</style>
