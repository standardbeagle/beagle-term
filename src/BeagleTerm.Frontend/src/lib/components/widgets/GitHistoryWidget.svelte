<script lang="ts">
  /**
   * Before and after a rebase, side by side, worked out by the host before anything is changed.
   * The right side can be edited: move, fold, reword, drop, and back through every step. That edits a draft on
   * the host, never the repository; Apply (HistoryApply) is what makes it real.
   */
  import { tick, untrack } from 'svelte';
  import type { GitClient } from '$lib/stores/git';
  import { normalizeRefill, panelArgs, refillRequest } from '$lib/stores/widget-refill';
  import { refillOnChange } from './git-watch';
  import { DraftEditor } from './history-draft.svelte';
  import { actionForKey, editAll, foldAllInto, leads, moveAllAfter, putIn, short, stepOf, type Action, type Chosen, type Edit } from './history-edit';
  import HistoryBase from './HistoryBase.svelte';
  import HistoryCommit from './HistoryCommit.svelte';
  import { createRowDrag } from './history-drag.svelte';
  import HistoryLists from './HistoryLists.svelte';
  import HistorySuggestions from './HistorySuggestions.svelte';
  import HistoryMessage from './HistoryMessage.svelte';
  import HistoryVersions from './HistoryVersions.svelte';
  import { createMessageEditor } from './history-message.svelte';
  import { createCommitSplitter } from './history-splitting.svelte';
  import HistoryApply from './HistoryApply.svelte';
  import { foldAll, suggest, type Suggestion } from './history-suggest';
  import HistoryUnfinished from './HistoryUnfinished.svelte';
  import HistoryFind from './HistoryFind.svelte';
  import HistoryOpenFiles from './HistoryOpenFiles.svelte';
  import HistoryProposal from './HistoryProposal.svelte';
  import HistoryPush from './HistoryPush.svelte';
  import { Pusher } from './history-push.svelte';
  import HistorySplit from './HistorySplit.svelte';
  import HistoryTest from './HistoryTest.svelte';
  import HistoryTestRuns from './HistoryTestRuns.svelte';
  import { Tester } from './history-test.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { managerConnectionKey } from '$lib/utils/connection';
  import { commitOf } from './history-split';
  import { type Answer, answer, fileName, keyOf, type QuestionKey, type Take } from './history-answers';
  import { nextRead, type OnPanelData } from '$lib/utils/read-order';
  import {
    asItIs, barCells, baseName, count, extractHistory, fileStatus, findCommits, foldRuns, hasColumns, inPieces, isRun, isSameList, layout,
    refusalText, requestedOnto, textsOf, title, GAP, ROW, type ResultRow, type Run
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
  const columns = $derived(all && foldRuns(all, (h) => opened.has(h) || h === selected || h === anchor || h === message.writing || h === apart.splitting || fails(h)));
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
  const beside = $derived.by(() => folded && !apart.splittingNow
    && !(result?.after.find((r) => r.sources.some((s) => s.hash === selected))?.sources ?? [selectedRow]).some((s) => s?.questions.length));
  $effect.pre(() => {
    // The keys go on in the list that stays.
    const on = folded ? document.activeElement : null;
    if (!(on instanceof HTMLElement) || on.dataset.side !== 'before' || !root?.contains(on)) return;
    untrack(() => void focusRow('after', resultWith(on.dataset.hash ?? null)?.hash ?? result?.after[0]?.hash ?? ''));
  });
  let root = $state<HTMLElement | null>(null);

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
    selected = anchor = folding = apart.moving = null;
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
    (canEdit && !(action === 'squash' && message.writingNow) ? editAll(action, plan, targets(hash), order, (p) => textsOf(preview, p)) : null);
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
    if (!canEdit || message.writingNow) return;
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
    const made = canEdit && !message.writingNow && putIn(plan, path, into, texts, chosen);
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

  const message = createMessageEditor({
    get canEdit() { return canEdit; },
    get plan() { return plan; },
    get order() { return order; },
    get texts() { return texts; },
    original: (hash) => preview?.rows.find((r) => r.hash === hash)?.message ?? '',
    onLeave: (hash) => void focusRow('after', hash),
    onSave: (plan, hash) => make(plan && { name: `New message for ${quoted(hash)}`, plan }, hash)
  });

  const apart = createCommitSplitter({
    get canEdit() { return canEdit; },
    get plan() { return plan; },
    get order() { return order; },
    get allowed() { return !!preview?.canSplit && !!preview.draft; },
    get writing() { return message.writingNow; },
    quoted,
    onStart: (hash) => { selected = hash; anchor = null; },
    onPickPlace: () => { folding = null; },
    focusPanel: () => root?.querySelector<HTMLElement>('.split')?.focus(),
    focusCommit: (hash, side) => void focusRow(side ?? (resultWith(hash) ? 'after' : 'before'), resultWith(hash)?.hash ?? hash),
    onSplit: make
  });

  /** The commits to fold into another one, oldest first, while that other one is being chosen. */
  let folding = $state.raw<string[] | null>(null);
  const picking = $derived(folding && canEdit && folding.every((h) => leads(plan, h)) ? folding : null);

  /** The next commit that is chosen is where something goes, so nothing else can be done to one. */
  const choosing = $derived(!!picking || !!apart.movingNow);

  function pickTarget(hash: string): void {
    folding = targets(hash);
    void focusRow('after', hash);
  }

  function stopPicking(): void {
    if (apart.movingNow) { apart.moving = null; void apart.toSplit(); return; }
    // Back to where the choosing began, which need not be the selected commit.
    const hash = selected && folding?.includes(selected) ? selected : folding?.[0];
    folding = null;
    if (hash) void focusRow('after', hash);
  }

  function goesInto(target: string): void {
    // It is not in the result, and a commit with only its title would be. Still choosing.
    if (preview?.rows.find((r) => r.hash === target)?.outcome === 'already-there') return;
    if (apart.movingNow) { apart.moveTo(target); return; }
    const made = picking && foldAllInto(plan, picking, target, texts);
    // One of them, or one that is dropped: still choosing.
    if (!made) return;
    folding = null;
    make(made, target);
  }

  const drag = createRowDrag({
    get rows() { return columns?.after ?? []; },
    get allowed() { return canEdit && !choosing; },
    targets,
    onDrop: (hashes, before, hash) => make(moveAllAfter(plan, hashes, before, texts), hash, true)
  });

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
    if (!choosing && plain && key === 'r' && !event.shiftKey) { void message.write(hash); return true; }
    if (!choosing && plain && key === 'u' && !event.shiftKey) { void chooseFile(hash); return true; }
    if (!choosing && plain && (key === 'x' || key === 'm') && !event.shiftKey) { void apart.startSplit(hash); return true; }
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

</script>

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
    <button type="button" title="Split… (X)" disabled={!canEdit || message.writingNow || !apart.canSplit(hash)} onclick={() => void apart.startSplit(hash)}>Split…</button>
  {/if}
{/snippet}

{#snippet changes(hash: string)}
  {@render action('up', 'Move up', 'Alt+K')}
  {@render action('down', 'Move down', 'Alt+J')}
  {@render action('fold', 'Fold into the one below', 'F')}
  {@render action('squash', 'Fold and join messages', 'S')}
  <button type="button" title="Fold into… (Shift+F)" disabled={!canEdit || plan.steps.length <= chosen.length} onclick={() => pickTarget(hash)}>Fold into…</button>
  {#if chosen.length === 1}
    <button type="button" title="Edit message (R)" disabled={!message.canWrite(hash)} onclick={() => void message.write(hash)}>Edit message</button>
    {@render splitButton(hash)}
  {/if}
  {@render action('drop', 'Drop', 'D')}
{/snippet}

{#snippet commitActs()}
  {#if preview?.draft && selectedRow}
    <div class="actions" role="group" aria-label="Change this commit">
      {#if leads(plan, selectedRow.hash)}
        {@render changes(selectedRow.hash)}
      {:else}
        {@render action('back', plan.dropped.includes(selectedRow.hash) ? 'Put back' : 'Take out again', null)}
        {#if !plan.dropped.includes(selectedRow.hash)}{@render splitButton(selectedRow.hash)}{/if}
      {/if}
    </div>
  {/if}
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
  <HistoryBase
    {preview}
    {base}
    {wanted}
    {client}
    {connected}
    {loading}
    updating={draft.updating}
    canFind={!!all && all.before.length > 8}
    onLoad={(onto) => void load(onto)}
    onFind={() => (finding = true)}
  />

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
          writing={message.writingNow}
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
          busy={loading || pending || draft.updating || message.writingNow}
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
        <HistoryVersions {draft} {connected} />
      {/if}

      <div class="work" class:beside>
      <div class="about">
      {#if suggestions.length}
        <HistorySuggestions {suggestions} {folds} bind:all={allSuggestions} disabled={!canEdit || message.writingNow} onTake={take} />
      {/if}

      {#if message.writing && message.writingNow}
        <HistoryMessage {message} subject={quoted(message.writing)} disabled={!canEdit} />
      {/if}

      {#if apart.splittingNow}
        {#key apart.splittingNow}
          <div hidden={peeking || !!apart.movingNow}>
            <HistorySplit
              {client}
              {plan}
              name={apart.splittingNow}
              subject={quoted(apart.splittingNow)}
              disabled={!canEdit || message.writingNow}
              bind:chosen={apart.splitChosen}
              bind:message={apart.splitMessage}
              onSplit={apart.split}
              onMove={apart.pickPlace}
              onClose={apart.stopSplit}
            />
          </div>
        {/key}
      {/if}

      {#if apart.movingNow}
        <div class="detail" role="status">
          <span>Move {count(apart.movingNow.changes.size, 'change')} from {quoted(apart.splittingNow!)} into which commit? Click it, or go to it with J and K and press Enter. It keeps its own message.</span>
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
        <HistoryCommit
          {preview}
          {plan}
          {base}
          {texts}
          row={selectedRow}
          result={selectedResult}
          updating={draft.updating}
          {canEdit}
          {typing}
          {ticked}
          {answerTexts}
          tester={showsTests ? tester : null}
          onAnswer={answerQuestion}
          onAskAgain={askAgain}
          acts={commitActs}
        />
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
        <HistoryLists
          {columns}
          {preview}
          {plan}
          {base}
          {folded}
          {peeking}
          {leftOut}
          {marked}
          {selected}
          {drag}
          {picking}
          splitting={apart.movingNow ? apart.splittingNow : null}
          {tester}
          {markOf}
          onSelect={select}
          onOpen={openRun}
          onCompare={(on) => void compare(on)}
        />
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
            disabled={!canEdit || message.writingNow}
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
  .cell button,
  .actions button,
  .refused button {
    background: var(--surface-raised);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    padding: 1px 8px;
    cursor: pointer;
  }
  button:disabled { opacity: 0.5; cursor: default; }
  button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  .updating,
  .empty,
  .label,
  .note { color: var(--text-muted); }
  .empty { padding: 16px 0; }
  .problem { margin-top: 8px; padding: 6px 8px; border: 1px solid var(--intent-warning); border-radius: 4px; }
  h3 { margin: 10px 0 6px; font-size: calc(14 * var(--px)); }
  .bar { display: flex; flex-wrap: wrap; align-items: baseline; gap: 4px 18px; margin-bottom: 8px; }
  .bar.updating { opacity: 0.5; }
  .refused, .actions { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
  .actions { margin-top: 4px; }
  .cell { display: flex; align-items: baseline; gap: 6px; }
  .cell.warn .value { color: var(--intent-warning); }
  .cell.good .value { color: var(--intent-success); }
  .note { margin: 6px 0 10px; }
  .files { margin: 0 0 10px; padding-left: 16px; max-height: 180px; overflow: auto; }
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
</style>
