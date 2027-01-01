<script lang="ts" module>
  import type { InboxAct, InboxEntry } from '$lib/utils/inbox-items';
  import { attentionAct } from '$lib/utils/plan-overview';

  /** A button's words for an act (§3.6). Never "Approve": answering happens in the dialog or chat. */
  export function actLabel(act: InboxAct): string {
    switch (act.act) {
      case 'open': return act.ref.to === 'chat' ? 'Open the chat' : act.ref.to === 'task' ? 'Open the task' : 'Open the terminal';
      case 'go-terminal': return 'Go to terminal';
      case 'show-terminal': return 'Open its terminal';
      case 'open-listed': return attentionAct(act.wait).label;
      case 'open-review': return 'Review';
      case 'answer-interview': return 'Answer';
      case 'answer-in-chat': return 'Answer in chat';
      case 'show-dialog': return 'Show dialog';
      case 'ask-secret': return 'Answer';
      case 'reconnect': return 'Reconnect';
      case 'replace-now': return 'Replace…';
      case 'replace-all': return 'Replace all…';
      case 'keep-older': return 'Keep older server';
      case 'retry': return 'Retry';
      case 'restart': return 'Open';
      case 'open-notices': return act.asks ? 'Answer' : 'Read';
      case 'take-over': return 'Take over here';
      case 'dismiss':
      case 'dismiss-held': return 'Dismiss';
      case 'clear-ask':
      case 'clear-local':
      case 'read-notice': return 'Clear';
      case 'ignore': return act.ignored ? 'Ignore' : 'Stop ignoring';
    }
  }

  /** Both lead to the same place: one button is enough. */
  export const sameWay = (a: InboxAct, b: InboxAct): boolean => a.act === b.act || ('ref' in a && 'ref' in b && a.ref !== null && a.ref === b.ref);

  /** Every focusable row in Inbox order: Needs you, To review, then Working and No status when unfolded. */
  export function inboxOrder(
    lists: { needs: InboxEntry[]; review: InboxEntry[]; working: InboxEntry[]; noStatus?: InboxEntry[] },
    workingOpen: boolean,
    noStatusOpen = true
  ): InboxEntry[] {
    return [...lists.needs, ...lists.review, ...(workingOpen ? lists.working : []), ...(noStatusOpen ? lists.noStatus ?? [] : [])];
  }
</script>

<script lang="ts">
  import { hostLabelOf, hostTitleOf } from '$lib/utils/host-name';
  /**
   * The Inbox lens (spec v11 §3, phase 2a, read-only): Needs you as cards, To review and Working
   * as rows, Inbox zero when nothing is left. `section[aria-labelledby] > ul > li` (§5.3), one
   * roving tab stop over every item: ↑↓ Home End move, Enter opens (never approves), Ctrl+Enter
   * opens and stays. The card's button is its own Tab stop inside the item.
   */
  import { askText } from '$lib/utils/ask-text';
  import { answerAll } from '$lib/utils/account-ask';
  import PromptChoices from '../project/PromptChoices.svelte';
  import { projectSummaryStore } from '$lib/stores/project-summary.svelte';
  import { planAccess } from '$lib/stores/plan-access.svelte';
  import { isHeldElsewhere } from '$lib/utils/questions';
  import { onMount, tick } from 'svelte';
  import { openNode } from '$lib/utils/rail-open';
  import type { ActivateRef } from '$lib/utils/rail-nodes';
  import { goToTerminal as goToTerminalOf, terminalOf as terminalOfPost, type LedTo } from '$lib/utils/post-owner';
  import { flashTerminal } from '$lib/utils/flash-terminal';
  import { surfaces } from '$lib/stores/surfaces.svelte';
  import { posts } from '$lib/stores/posts.svelte';
  import { createListFocus } from '$lib/utils/list-focus.svelte';
  import { registerNavView, stepIndex, type NavAnswer, type NavContext } from '$lib/stores/view-nav';
  import { slide } from 'svelte/transition';
  import { cubicOut } from 'svelte/easing';
  import { SETTLE_DELAY_MS, SETTLE_DURATION_MS } from '$lib/actions/settle-height';

  // A card that comes or goes while the list is open ("held in another window" raised, then cleared when the
  // holder lets go) opens or closes its space after the settle delay, in one ease-out move, instead of
  // stepping every card below it. Not on the list's first paint (a local transition), none under reduced motion.
  function cardMotion() {
    const reduce = typeof matchMedia === 'function' && matchMedia('(prefers-reduced-motion: reduce)').matches;
    return reduce ? { duration: 0 } : { delay: SETTLE_DELAY_MS, duration: SETTLE_DURATION_MS, easing: cubicOut };
  }
  import { inboxStore } from '$lib/stores/inbox.svelte';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { railClock, railStore } from '$lib/stores/rail.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { actGoes, performInboxAct } from '$lib/utils/inbox-open';
  import { ignoredTerminals } from '$lib/stores/ask-clear';
  import { isStalled, LEAF_TONE, shortAge, stalledWord, type LeafStatus, type Quiet } from '$lib/utils/rail-nodes';
  import { quietOf } from '$lib/stores/rail.svelte';
  import { NO_STATUS_WORD } from '$lib/utils/activity-why';
  import type { OrbState } from './StateOrb.svelte';
  import ConsoleIcon from '../ConsoleIcon.svelte';
  import { consoleLink, consoleMachine } from '$lib/stores/console-identity';
  import type { DesktopProcess } from '$lib/types/desktop';
  import StateOrb from './StateOrb.svelte';
  import CountMark from '../marks/CountMark.svelte';
  import { processMessages } from '$lib/stores/process-messages.svelte';
  import { openMessages } from '$lib/stores/terminal-marks';
  import { unreadWords } from '$lib/utils/unread-messages';
  import MetaLine, { type MetaPhrase } from './MetaLine.svelte';
  import RailIcon, { type RailIconName } from './rail-icons.svelte';
  import InboxHistory from './InboxHistory.svelte';
  import GivenSection from '../posts/GivenSection.svelte';
  import { DISMISS_ALL_HINT, dismissAllLabel, noticeHeadline, onlyInforms } from '$lib/stores/post-model';
  import { openPostInColumn } from '$lib/utils/post-open';
  import { clock } from '$lib/utils/formats.svelte';
  import { given } from '$lib/stores/given.svelte';

  interface Props {
    onFocusWork?: (opts?: { executionId?: string }) => void;
    onLeave?: () => void;
  }

  let { onFocusWork, onLeave }: Props = $props();

  const inbox = inboxStore();
  const lists = $derived(inbox.lists);
  // Open by default: what is running is the first thing worth a glance; the header still folds it.
  let workingOpen = $state(true);
  let noStatusOpen = $state(true);
  const order = $derived(inboxOrder(lists, workingOpen, noStatusOpen));
  const empty = $derived(lists.needs.length === 0 && lists.review.length === 0);

  // The clock runs only while the lens is mounted (ages, countdowns).
  $effect(() => railClock.acquire());
  const now = $derived(railClock.now);

  let overlayManager: ReturnType<typeof getOverlayManager> | undefined;
  try {
    overlayManager = getOverlayManager();
  } catch {
    overlayManager = undefined;
  }

  /** The roving tab stop, by key; falls to the first item when its row leaves. */
  let stopKey = $state<string | null>(null);
  const stop = $derived(order.some((e) => e.key === stopKey) ? stopKey : (order[0]?.key ?? null));
  let listEl: HTMLDivElement | undefined = $state();

  const closedCount = $derived(desktopStore.detachedDesktops.length);

  function rowEl(key: string): HTMLElement | null {
    return listEl?.querySelector<HTMLElement>(`[data-inbox-key="${CSS.escape(key)}"]`) ?? null;
  }

  async function focusKey(key: string) {
    stopKey = key;
    await tick();
    rowEl(key)?.focus();
  }

  const listFocus = createListFocus({
    root: () => listEl,
    keys: () => order.map((e) => e.key),
    current: () => stopKey,
    focus: (key) => void focusKey(key)
  });

  /** Focus the lens's tab stop (the Inbox's own focusRail). */
  export function focusFirst(): boolean {
    if (!stop) return false;
    void focusKey(stop);
    return true;
  }

  /** Put focus on one entry, opening the section it is folded in. */
  export async function reveal(key: string): Promise<boolean> {
    if (lists.working.some((e) => e.key === key)) workingOpen = true;
    if (lists.noStatus.some((e) => e.key === key)) noStatusOpen = true;
    await tick();
    if (!rowEl(key)) return false;
    await focusKey(key);
    return true;
  }

  export function hasFocus(): boolean {
    return !!listEl?.contains(document.activeElement);
  }

  function run(act: InboxAct | null, stay = false) {
    if (!act) return;
    performInboxAct(act, {
      chats: overlayManager,
      focusWork: onFocusWork,
      stay: stay || !actGoes(act),
      say: (t) => railStore.say(t),
      notice: (t) => railStore.notice(t)
    });
  }

  const ignored = $derived(ignoredTerminals());
  /** What the user put off: back by itself at its time, or now. */
  const snoozed = $derived(posts.snoozed);

  /** A message that wants something done, or a terminal another window holds: opening it does not settle it, as it does the other rows of To review. */
  const staysUntilCleared = (e: InboxEntry): boolean => !!e.clear && ((e.item.kind === 'project-notice' && e.item.action) || isHeldElsewhere(e));

  /** Hide one card's ask. The keyboard goes to the next card (else the one before), so a run of them clears by key. */
  function clear(entry: InboxEntry) {
    const act = entry.clear ?? entry.dismiss;
    if (!act) return;
    const at = order.findIndex((x) => x.key === entry.key);
    const next = order[at + 1] ?? order[at - 1];
    const held = rowEl(entry.key)?.contains(document.activeElement) ?? false;
    run(act, true);
    if (held && next) void focusKey(next.key);
  }

  /** Brings back what was hidden here; the button goes with it, so the keyboard stays with the list. */
  function showHidden() {
    inbox.showHidden();
    listEl?.focus();
  }

  /** Exactly what is listed at the press: each act names its own ask, so one arriving meanwhile stays. */
  function clearAll() {
    for (const act of lists.needs.flatMap((e) => e.clear ?? e.dismiss ?? [])) run(act, true);
    listEl?.focus();
  }

  /** Under To review: the listed messages that ask nothing and want nothing done. */
  const toDismiss = $derived.by(() => {
    const listed = new Set(lists.review.flatMap((e) => (e.item.kind === 'project-notice' ? `${e.item.windowKey} ${e.item.noticeId}` : [])));
    return posts.inInbox.filter((p) => listed.has(`${p.windowKey} ${p.id}`) && onlyInforms(p));
  });

  function dismissAll() {
    posts.dismissAll(toDismiss);
    listEl?.focus();
  }

  // --- The leader's Inbox commands (leader-entry.ts) ---
  /** The rows, with Working unfolded when it is all there is; an empty Inbox takes the focus itself, so Esc leaves it. */
  async function rows(): Promise<InboxEntry[]> {
    if (order.length === 0 && lists.working.length > 0) workingOpen = true;
    await tick();
    if (order.length === 0) listEl?.focus();
    return order;
  }

  const NOTHING = 'Nothing in the Inbox';

  async function step(by: 1 | -1): Promise<NavAnswer> {
    const all = await rows();
    if (all.length === 0) return NOTHING;
    const to = stepIndex(all.findIndex((e) => e.key === stopKey), by, all.length);
    await focusKey(to === null ? stop! : all[to].key);
    if (to === null) return by === 1 ? 'This is the last item' : 'This is the first item';
  }

  /** Act on the selected item. One the user cannot see selected is selected first, never acted on. */
  async function onSelected(ctx: NavContext, act: (entry: InboxEntry) => NavAnswer | Promise<NavAnswer>): Promise<NavAnswer> {
    const all = await rows();
    const entry = all.find((e) => e.key === stop);
    if (!entry) return NOTHING;
    if (!listFocus.holds(ctx.fromSearch)) {
      await focusKey(entry.key);
      return `Selected "${entry.title}". Give the command again to act on it.`;
    }
    return act(entry);
  }

  /** The terminal a post or a review leads to: the one it is about, else its asker's. Undefined for any other item. */
  function ledTo(entry: InboxEntry): LedTo | undefined {
    const it = entry.item;
    if (it.kind === 'surface') {
      const about = surfaces.all.find((s) => s.ownerProcessId === it.ownerProcessId && s.id === it.surfaceId)?.terminal;
      return about ?? { processId: it.ownerProcessId, name: null };
    }
    const post = it.kind === 'project-notice' ? posts.forProject(it.windowKey).find((p) => p.id === it.noticeId) : undefined;
    return post && terminalOfPost(post);
  }

  /** Where opening any other item goes. */
  function placeOf(entry: InboxEntry): ActivateRef | null {
    const open = entry.open ?? entry.act;
    return open && 'ref' in open ? open.ref : null;
  }

  async function goToTerminal(entry: InboxEntry): Promise<NavAnswer> {
    const led = ledTo(entry);
    if (led) {
      const why = await goToTerminalOf(led);
      if (why) return `"${entry.title}": ${why}`;
      onFocusWork?.();
      return;
    }
    const place = placeOf(entry);
    if (!place) return `"${entry.title}" has no terminal on an open desktop`;
    // On a question's own row this is the way to its terminal: another question of that terminal does not come up over it.
    openNode(place, overlayManager, { ask: entry.item.kind === 'thread' });
    if (place.to === 'process') flashTerminal(place);
    onFocusWork?.();
  }

  onMount(() => registerNavView('inbox', {
    open: async () => {
      if ((await rows()).length === 0) return NOTHING;
      focusFirst();
    },
    next: () => step(1),
    prev: () => step(-1),
    nextNeeding: async () => {
      const entry = inbox.advance();
      if (entry && (await reveal(entry.key))) return;
      if ((await rows()).length > 0) focusFirst();
      return 'Nothing needs you';
    },
    act: (ctx) => onSelected(ctx, (entry) => {
      const act = entry.act ?? entry.open;
      if (!act) return `"${entry.title}" needs nothing from you`;
      run(act);
    }),
    terminal: (ctx) => onSelected(ctx, goToTerminal),
    dismiss: (ctx) => onSelected(ctx, (entry) => {
      if (!entry.clear && !entry.dismiss) return `"${entry.title}" cannot be cleared: it goes when it is dealt with`;
      clear(entry);
    })
  }));

  /** Esc on the empty list itself, which has no row to take it. */
  function handleListKeydown(e: KeyboardEvent) {
    if (e.key !== 'Escape' || e.target !== e.currentTarget) return;
    e.preventDefault();
    onLeave?.();
  }

  function handleKeydown(e: KeyboardEvent, entry: InboxEntry) {
    // Keys on the card's own button are the button's (Enter/Space press it).
    if (e.target !== e.currentTarget) return;
    const at = order.findIndex((x) => x.key === entry.key);
    let next: InboxEntry | undefined;
    switch (e.key) {
      case 'ArrowDown': next = order[Math.min(at + 1, order.length - 1)]; break;
      case 'ArrowUp': next = order[Math.max(at - 1, 0)]; break;
      case 'Home': next = order[0]; break;
      case 'End': next = order[order.length - 1]; break;
      case 'Enter':
        e.preventDefault();
        run(entry.open, e.ctrlKey || e.metaKey);
        return;
      case 'Delete':
        if (!entry.clear && !entry.dismiss) return;
        e.preventDefault();
        clear(entry);
        return;
      case 'Escape':
        e.preventDefault();
        onLeave?.();
        return;
      case 'w':
      case 'W':
        // Ctrl+W must never close the desktop behind the rail (§5.1).
        if (e.ctrlKey && !e.shiftKey && !e.altKey) {
          e.preventDefault();
          e.stopPropagation();
          railStore.noteConsumedKey('Ctrl+W', 'Ctrl+W closes a desktop. Focus a row in Desktops to do that.');
        }
        return;
      default:
        return;
    }
    e.preventDefault();
    if (next) void focusKey(next.key);
  }

  /**
   * A thread drawn stalled, by the rail row's rule (§2.4): working, and silent past the shared
   * threshold. Computed here rather than in `buildInbox` so output does not rebuild the lists; the
   * entry stays in Working, as the leaf stays working.
   */
  /** The daemon's quiet for a working thread row (ActivityQuiet), or null: never decided here from a timestamp. */
  function stalledOf(entry: InboxEntry): Quiet | null {
    if (entry.item.kind !== 'thread') return null;
    const quiet = quietOf(entry.item.node, now);
    return isStalled(entry.item.node.status, quiet) ? quiet : null;
  }

  /** "no output for 12m", with what the daemon checked before it said so ("no tool or subagent is running"). */
  function stalledPhrase(quiet: Quiet): MetaPhrase {
    const text = stalledWord(quiet, now);
    return { key: 'p0', text, ...(quiet.why ? { title: `${text}, and ${quiet.why}` } : {}) };
  }

  function orbOf(entry: InboxEntry): OrbState {
    return stalledOf(entry) ? 'stalled' : entry.orb;
  }

  /** The arc turns for every working row the user is not being told is stalled. */
  function flowOf(entry: InboxEntry): boolean {
    return orbOf(entry) === 'working';
  }

  /** The desktop's console, when the row is about one: it says the machine its next command runs on. */
  function consoleOf(entry: InboxEntry): DesktopProcess | undefined {
    const n = entry.item.kind === 'thread' || entry.item.kind === 'outcome' ? entry.item.node : null;
    return n?.kind === 'process' && n.console ? desktopStore.desktops.find((d) => d.id === n.desktopId)?.processes.find((p) => p.id === n.processId) : undefined;
  }

  /** What the row IS, beside what state it is in: the glyph the rail and tabs already use. */
  function kindIconOf(entry: InboxEntry): RailIconName {
    const it = entry.item;
    switch (it.kind) {
      case 'thread':
      case 'outcome': {
        const n = it.node;
        if (n.kind === 'agent') return 'agent';
        if (n.kind === 'task') return 'task';
        if (n.kind === 'terminal') return n.pty ? 'tty' : 'shell';
        if (n.kind === 'process') return n.tile ? 'tty' : 'shell';
        return 'folder';
      }
      case 'unplaced':
        return 'agent';
      case 'request':
        return it.request === 'credential' || it.request === 'secret' ? 'key' : 'server';
      case 'host':
      case 'notice':
        return 'server';
      case 'return':
        return 'retry';
      case 'surface':
        return 'check';
      case 'project-notice':
        return 'inbox';
      case 'listed':
        return it.wait.itemId !== null ? 'task' : it.wait.owner ? 'agent' : it.wait.kind === 'outage' ? 'server' : 'inbox';
    }
  }

  /**
   * A terminal card's context line: where it works and what it is (project · agent), then its host by its one label
   * (the other names in the tooltip), then its desktop when that says something more.
   */
  function contextOf(entry: InboxEntry): MetaPhrase[] {
    const card = entry.card;
    if (!card) return [];
    const out: MetaPhrase[] = [];
    // Not the card's own title a second time: a program named after its terminal is its own "agent"
    // ("shop-api · claude-auth-tokens" under "claude-auth-tokens").
    const suffix = ` · ${entry.title}`;
    const context = card.context === entry.title ? '' : card.context?.endsWith(suffix) ? card.context.slice(0, -suffix.length) : card.context;
    if (context) out.push({ key: 'ctx', text: context, title: card.context ?? context, elide: true });
    entry.where.forEach((text, i) => out.push({ key: `w${i}`, text, title: entry.whereTitle ?? text }));
    return out;
  }

  /**
   * A terminal card's activity line: the state word, the agent's own words for what it is doing, how long it has been
   * on its task, and the work it holds behind it. The row's other phrases follow unless the card already said them.
   */
  function activityOf(entry: InboxEntry): MetaPhrase[] {
    const card = entry.card!;
    const out: MetaPhrase[] = [];
    const stalled = stalledOf(entry);
    const [state, ...rest] = entry.phrases;
    if (state) out.push(stalled ? stalledPhrase(stalled) : { key: 'p0', text: state, tone: toneOf(entry) });
    // The question has its own line below: a title that only repeats it is not said twice.
    const asked = card.said ? askOf(entry)?.toLowerCase().includes(card.said.toLowerCase()) : false;
    if (card.said && card.said !== state && !asked) out.push({ key: 'said', text: card.said, title: card.said, elide: true });
    if (card.onTask) out.push({ key: 'task', text: card.onTask });
    rest.forEach((text, i) => {
      if (text !== card.said) out.push({ key: `p${i + 1}`, text });
    });
    // The work it holds, unless a phrase already said it ("waiting on 1 subagent").
    if (card.work && !rest.some((t) => t.includes(card.work!))) out.push({ key: 'work', text: card.work });
    return out;
  }

  /**
   * What a terminal waiting on you is asking, in its own words: the daemon's evidence for the wait (an agent's hook,
   * `bctl activity report --evidence`). "terminal waits for input" said that something waited, not what.
   */
  function askOf(entry: InboxEntry): string | null {
    if (entry.item.kind === 'unplaced') return askText(entry.item.ask);
    if (entry.section !== 'needs' || entry.item.kind !== 'thread') return null;
    const id = (entry.item.node as { activityId?: string | null }).activityId;
    const a = id ? processActivity.get(id) : undefined;
    return a?.state === 'needs-input' ? askText(a.evidence) : null;
  }

  function machineOf(entry: InboxEntry): MetaPhrase[] {
    const cli = consoleOf(entry);
    const label = cli && consoleMachine(cli)?.label;
    return label ? [{ key: 'machine', text: label }] : [];
  }

  function metaOf(entry: InboxEntry): MetaPhrase[] {
    if (entry.card) return activityOf(entry);
    const out: MetaPhrase[] = [];
    const stalled = stalledOf(entry);
    entry.phrases.forEach((text, i) => {
      if (i === 0 && stalled) out.push(stalledPhrase(stalled));
      else out.push({ key: `p${i}`, text, tone: i === 0 ? toneOf(entry) : undefined });
    });
    entry.where.forEach((text, i) => out.push({ key: `w${i}`, text, title: text, elide: i === 0 }));
    return out;
  }

  /** A thread's state word takes its leaf's tone (`LEAF_TONE`), so the row and the rail agree. */
  const ORB_TONE: Partial<Record<InboxEntry['orb'], LeafStatus>> = {
    needs: 'needs', fail: 'failed', off: 'disconnected', unv: 'unverified', done: 'done'
  };

  function toneOf(entry: InboxEntry): MetaPhrase['tone'] {
    if (entry.item.kind === 'thread') return LEAF_TONE[entry.item.node.status];
    const status = ORB_TONE[entry.orb];
    return status ? LEAF_TONE[status] : undefined;
  }

  function ageOf(entry: InboxEntry): string | null {
    return entry.since !== undefined ? shortAge(entry.since, now) : null;
  }

  /** The terminal a row is about, when it is about one. */
  function terminalOf(entry: InboxEntry): string | null {
    const it = entry.item;
    if (it.kind === 'unplaced') return it.daemonProcessId;
    if (it.kind === 'listed') return it.wait.owner?.processId ?? null;
    return (it.kind === 'thread' || it.kind === 'outcome') && 'activityId' in it.node ? it.node.activityId : null;
  }
  /** Messages that terminal's agent has not read (the daemon's count). */
  const unreadOf = (entry: InboxEntry): number => processMessages.unread(terminalOf(entry));

  function secondsLeft(entry: InboxEntry): number | null {
    return entry.deadline !== undefined ? Math.max(0, Math.ceil((entry.deadline - now) / 1000)) : null;
  }

  /** The headline's tooltip: the name, and the command line it runs when the name is not that. */
  function titleOf(entry: InboxEntry): string {
    return entry.card?.detail ? `${entry.title}\n${entry.card.detail}` : entry.title;
  }

  function nameOf(entry: InboxEntry): string {
    const age = ageOf(entry);
    const card = entry.card;
    const lead = card ? [entry.title, card.context, card.host, ...entry.where].filter(Boolean) as string[] : [entry.title];
    const meta = card ? activityOf(entry).map((p) => p.text) : [...entry.phrases, ...entry.where];
    const unread = unreadOf(entry);
    return [...lead, ...machineOf(entry).map((m) => m.text), ...meta, entry.status, unread ? unreadWords(unread) : null, age ? `${age} ago` : null]
      .filter(Boolean)
      .join(', ');
  }
</script>

{#snippet mailMark(entry: InboxEntry)}
  {@const id = terminalOf(entry)}
  {#if id}
    <CountMark kind="message" size="small" count={unreadOf(entry)} label={unreadWords(unreadOf(entry))}
      tabindex={entry.key === stop ? 0 : -1} onopen={(el) => openMessages([id], entry.title, el)} />
  {/if}
{/snippet}

<!-- svelte-ignore a11y_no_static_element_interactions (focusable only while empty, by a command, so Esc can leave it) -->
<div class="inbox" bind:this={listEl} data-testid="inbox-lens" tabindex="-1"
  onkeydown={handleListKeydown} onfocusin={listFocus.onfocusin} onfocusout={listFocus.onfocusout}>
  <GivenSection list={given} />
  {#if empty}
    <div class="zero" data-testid="inbox-zero">
      <span class="zero-mark"><RailIcon name="check" size={16} /></span>
      <span class="zero-title">Inbox zero</span>
      <span class="zero-sub">
        {inbox.hidden > 0 ? 'Nothing else needs you.'
          : closedCount > 0
          ? 'Nothing needs you. What ended on a closed desktop is not listed here.'
          : 'Nothing needs you, and nothing ended unseen.'}
      </span>
    </div>
  {/if}

  {#if lists.needs.length > 0}
    <section aria-labelledby="inbox-sec-needs" data-testid="inbox-needs">
      <div class="sec-row">
        <h3 class="sec" id="inbox-sec-needs"><span>Needs you</span><span class="n" data-testid="inbox-needs-count">{inbox.count}</span><span class="line"></span></h3>
        {#if lists.needs.some((e) => e.clear || e.dismiss)}
          <button type="button" class="clear-all" onclick={clearAll} data-testid="inbox-clear-all"
            title="Hide everything here that has an X. Nothing is answered; a new ask shows again.">Clear all</button>
        {/if}
      </div>
      <ul>
        {#each lists.needs as entry (entry.key)}
          {@const left = secondsLeft(entry)}
          <!-- svelte-ignore a11y_no_noninteractive_tabindex, a11y_no_noninteractive_element_interactions
               §5.3: the Inbox is a list of focusable items (one roving stop), not a tree or a grid. -->
          <li
            class="card"
            transition:slide={cardMotion()}
            tabindex={entry.key === stop ? 0 : -1}
            data-roving
            aria-label={nameOf(entry)}
            data-inbox-key={entry.key}
            data-kind={entry.item.kind}
            onkeydown={(e) => handleKeydown(e, entry)}
            onfocus={() => { stopKey = entry.key; }}
          >
            {#if entry.clear || entry.dismiss}{@render clearButton(entry)}{/if}
            <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions (the li owns the keys) -->
            <div class="body" class:clearable={entry.clear || entry.dismiss} onclick={() => run(entry.open)}>
              {@render lead(entry, entry.orb === 'needs')}
              <span class="tx">
                <span class="l1">
                  <span class="t" title={titleOf(entry)}>{entry.title}</span>
                  {@render mailMark(entry)}{#if ageOf(entry)}<span class="age">{ageOf(entry)}</span>{/if}
                </span>
                {#if entry.card}<span class="ctx" data-testid="inbox-card-context"><MetaLine phrases={contextOf(entry)} />{#if entry.card.host}<span class="host-chip" title={entry.card.hostTitle} data-testid="inbox-card-host">{entry.card.host}</span>{/if}</span>{/if}
                <MetaLine phrases={metaOf(entry)} />
                {#if askOf(entry)}<span class="ask" data-testid="inbox-ask" title={askOf(entry)}>{askOf(entry)}</span>{/if}
                {#if entry.hostLine && entry.hostLine.length > 0}
                  <span class="host-line">{entry.hostLine.join(' · ')}</span>
                {/if}
                {#if entry.foldedNeeds}
                  <span class="host-line">{entry.foldedNeeds} waiting on you there, unreachable until it is back</span>
                {/if}
              </span>
            </div>
            {#if entry.account}
              {@const ask = entry.account}
              <div class="choices" data-testid="inbox-account-choices">
                {#if ask.terminals.length > 1}<p>Your choice goes to all {ask.terminals.length} sessions.</p>{/if}
                <PromptChoices prompt={ask.prompt} agent="claude" mayNot={planAccess.mayNotAnswer}
                  onAnswer={(_, choice) => answerAll(ask, choice, projectSummaryStore.answer)} />
              </div>
            {/if}
            {#if entry.status || entry.act || entry.ignore}
              <div class="foot">
                {#if entry.status}<span class="status">{entry.status}{left !== null ? ` · ${left}s` : ''}</span>{/if}
                {#if entry.ignore}
                  <button
                    type="button"
                    class="act quiet"
                    tabindex={entry.key === stop ? 0 : -1}
                    title="Nothing this terminal asks is raised again until you turn it back on, under Ignored"
                    onclick={() => run(entry.ignore ?? null, true)}
                    data-testid="inbox-ignore"
                  >{actLabel(entry.ignore)}</button>
                {/if}
                {#if entry.act && entry.open && !sameWay(entry.act, entry.open)}
                  <button
                    type="button"
                    class="act quiet"
                    tabindex={entry.key === stop ? 0 : -1}
                    onclick={() => run(entry.open)}
                    data-testid="inbox-open"
                  >{actLabel(entry.open)}</button>
                {/if}
                {#if entry.act}
                  <button
                    type="button"
                    class="act"
                    class:answer={askOf(entry) !== null}
                    tabindex={entry.key === stop ? 0 : -1}
                    onclick={() => run(entry.act)}
                    data-testid="inbox-act"
                  >{actLabel(entry.act)}</button>
                {/if}
              </div>
            {/if}
          </li>
        {/each}
      </ul>
      {#if inbox.notListed > 0}
        <p class="not-listed" data-testid="inbox-not-listed">{inbox.notListed} more {inbox.notListed === 1 ? 'has' : 'have'} waited less long and {inbox.notListed === 1 ? 'is' : 'are'} not listed here.</p>
      {/if}
    </section>
  {/if}

  {#if inbox.hidden > 0}
    <p class="not-listed" data-testid="inbox-hidden">{inbox.hidden} hidden here, still open.
      <button type="button" class="show-hidden" data-testid="inbox-show-hidden" onclick={showHidden}>Show again</button></p>
  {/if}

  {#if lists.review.length > 0}
    <section aria-labelledby="inbox-sec-review" data-testid="inbox-review">
      <div class="sec-row">
        <h3 class="sec" id="inbox-sec-review"><span>To review</span><span class="n">{lists.review.length}</span><span class="line"></span></h3>
        {#if toDismiss.length > 0}
          <button type="button" class="clear-all" onclick={dismissAll} data-testid="inbox-dismiss-all" title={DISMISS_ALL_HINT}>{dismissAllLabel(toDismiss.length)}</button>
        {/if}
      </div>
      <ul>
        {#each lists.review as entry (entry.key)}
          {@render row(entry)}
        {/each}
      </ul>
    </section>
  {/if}

  {#if lists.working.length > 0}
    <section aria-labelledby="inbox-sec-working" data-testid="inbox-working">
      <h3 class="sec">
        <button
          type="button"
          class="fold"
          id="inbox-sec-working"
          aria-expanded={workingOpen}
          onclick={() => { workingOpen = !workingOpen; }}
        >
          <span class="chev" class:open={workingOpen}><RailIcon name="chev" /></span>
          <span>Working</span><span class="n">{lists.working.length}</span>
        </button>
        <span class="line"></span>
      </h3>
      {#if workingOpen}
        <ul>
          {#each lists.working as entry (entry.key)}
            {@render row(entry)}
          {/each}
        </ul>
      {/if}
    </section>
  {/if}

  {#if lists.noStatus.length > 0}
    <section aria-labelledby="inbox-sec-no-status" data-testid="inbox-no-status">
      <h3 class="sec">
        <button
          type="button"
          class="fold"
          id="inbox-sec-no-status"
          title="Agents that have not said whether they are working or done"
          aria-expanded={noStatusOpen}
          onclick={() => { noStatusOpen = !noStatusOpen; }}
        >
          <span class="chev" class:open={noStatusOpen}><RailIcon name="chev" /></span>
          <span>{NO_STATUS_WORD}</span><span class="n">{lists.noStatus.length}</span>
        </button>
        <span class="line"></span>
      </h3>
      {#if noStatusOpen}
        <ul>
          {#each lists.noStatus as entry (entry.key)}
            {@render row(entry)}
          {/each}
        </ul>
      {/if}
    </section>
  {/if}

  {#if ignored.length > 0}
    <section aria-labelledby="inbox-sec-ignored" data-testid="inbox-ignored">
      <h3 class="sec" id="inbox-sec-ignored"><span>Ignored</span><span class="n">{ignored.length}</span><span class="line"></span></h3>
      <ul>
        {#each ignored as t (t.processId)}
          <li class="ignored">
            <span class="t" title={t.title}>{t.title}</span>
            {#if t.hostKey && t.hostKey !== 'local'}<span class="host-chip" title={hostTitleOf(t.hostKey)}>{hostLabelOf(t.hostKey)}</span>{/if}
            <button type="button" class="act quiet"
              aria-label={`Stop ignoring “${t.title}”`}
              onclick={() => run({ act: 'ignore', daemonProcessId: t.processId, ignored: false }, true)}
              data-testid="inbox-unignore">Stop ignoring</button>
          </li>
        {/each}
      </ul>
    </section>
  {/if}

  {#if snoozed.length > 0}
    <section aria-labelledby="inbox-sec-snoozed" data-testid="inbox-snoozed">
      <h3 class="sec" id="inbox-sec-snoozed"><span>Snoozed</span><span class="n">{snoozed.length}</span><span class="line"></span></h3>
      <ul>
        {#each snoozed as p (`${p.hostKey}\u0000${p.id}`)}
          <li class="ignored" data-testid="inbox-snoozed-item">
            <button type="button" class="t open" title={noticeHeadline(p)} onclick={(e) => openPostInColumn(p, { focus: true, from: e.currentTarget })}>{noticeHeadline(p)}</button>
            <span class="back">{clock(Date.parse(p.snoozedUntil!), now)}</span>
            <button type="button" class="act quiet" aria-label={`Wake “${noticeHeadline(p)}” now`} data-testid="inbox-wake"
              onclick={() => void posts.snooze([p], null).then((refused) => { if (refused) railStore.notice(refused); })}>Wake now</button>
          </li>
        {/each}
      </ul>
    </section>
  {/if}

  <InboxHistory />
</div>

{#snippet clearButton(entry: InboxEntry)}
  <button
    type="button"
    class="clear"
    tabindex={entry.key === stop ? 0 : -1}
    aria-label={`Clear “${entry.title}”`}
    title="Clear (Delete). Nothing is answered; a new ask shows again."
    onclick={() => clear(entry)}
    data-testid="inbox-clear"
  ><svg viewBox="0 0 10 10" width="10" height="10" aria-hidden="true"><path d="M2 2l6 6M8 2l-6 6" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" /></svg></button>
{/snippet}

{#snippet lead(entry: InboxEntry, halo: boolean)}
  {@const cli = consoleOf(entry)}
  <span class="lead" data-s={orbOf(entry)}>
    {#if cli}
      <ConsoleIcon state={orbOf(entry)} link={consoleLink(cli)} />
    {:else}
      <span class="kind" data-icon={kindIconOf(entry)}><RailIcon name={kindIconOf(entry)} /></span>
      <span class="badge"><StateOrb state={orbOf(entry)} flow={flowOf(entry)} {halo} size={10} /></span>
    {/if}
  </span>
{/snippet}

{#snippet row(entry: InboxEntry)}
  <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_noninteractive_tabindex, a11y_no_noninteractive_element_interactions
       §5.3: a list of focusable items with one roving stop; the keys are handled on keydown. -->
  <li
    class="row"
    class:clearable={staysUntilCleared(entry)}
    tabindex={entry.key === stop ? 0 : -1}
    data-roving
    aria-label={nameOf(entry)}
    data-inbox-key={entry.key}
    data-kind={entry.item.kind}
    onkeydown={(e) => handleKeydown(e, entry)}
    onfocus={() => { stopKey = entry.key; }}
    onclick={(e) => { if ((e.target as HTMLElement).closest('button')) return; run(entry.open ?? (isHeldElsewhere(entry) ? null : entry.act)); }}
  >
    {@render lead(entry, false)}
    <span class="tx">
      <span class="l1">
        <span class="t" title={titleOf(entry)}>{entry.title}</span>
        {@render mailMark(entry)}{#if ageOf(entry)}<span class="age">{ageOf(entry)}</span>{/if}
      </span>
      {#if entry.card}<span class="ctx" data-testid="inbox-card-context"><MetaLine phrases={contextOf(entry)} />{#if entry.card.host}<span class="host-chip" title={entry.card.hostTitle} data-testid="inbox-card-host">{entry.card.host}</span>{/if}</span>{/if}
      <MetaLine phrases={[...machineOf(entry), ...metaOf(entry)]} />
      {#if entry.subagents?.length}
        <ul class="subs" data-testid="inbox-subagents">
          {#each entry.subagents as sub, i (i)}
            <li class:waiting={!!sub.waitingOn} title={[sub.kind, sub.doing, sub.waitingOn && `waiting on ${sub.waitingOn}`].filter(Boolean).join(' · ')}>
              <span class="sub-kind">{sub.kind}</span>
              {#if sub.waitingOn}<span class="sub-wait">waiting on {sub.waitingOn}</span>{/if}
              {#if sub.doing}<span class="sub-doing">{sub.doing}</span>{/if}
            </li>
          {/each}
        </ul>
      {/if}
    </span>
    {#if entry.act && entry.act !== entry.open && entry.act.act !== 'restart'}
      <button
        type="button"
        class="act small"
        tabindex={entry.key === stop ? 0 : -1}
        onclick={() => run(entry.act)}
      >{actLabel(entry.act)}</button>
    {/if}
    {#if staysUntilCleared(entry)}{@render clearButton(entry)}{/if}
  </li>
{/snippet}

<style>
  .subs {
    margin: 3px 0 0;
    padding: 0 0 0 2px;
    gap: 1px;
    font-size: var(--fs-meta);
    color: var(--text-muted);
  }
  .subs li {
    display: flex;
    gap: 6px;
    min-width: 0;
    white-space: nowrap;
  }
  .subs li::before {
    content: '◯';
    font-size: 0.8em;
    opacity: 0.7;
  }
  .choices {
    padding: 0 10px 10px;
    color: var(--text-secondary);
  }

  .choices > p {
    margin: 0;
  }

  .not-listed {
    margin: 4px 10px;
    font-size: var(--fs-meta);
    color: var(--text-muted);
  }
  .sub-kind { flex: none; font-weight: 600; }
  .sub-wait { flex: none; color: var(--warning, #d29922); }
  .sub-doing { overflow: hidden; text-overflow: ellipsis; min-width: 0; }

  .inbox {
    outline: none;
    display: flex;
    flex-direction: column;
    gap: 4px;
    padding-bottom: 8px;
  }

  ul {
    list-style: none;
    margin: 0;
    padding: 0 6px 0 4px;
    display: flex;
    flex-direction: column;
    gap: 4px;
  }

  .sec {
    display: flex;
    align-items: center;
    gap: 6px;
    margin: 0;
    padding: 8px 10px 4px;
    font-size: var(--fs-meta);
    font-weight: 600;
    color: var(--text-muted);
    text-transform: none;
  }

  .sec-row {
    display: flex;
    align-items: center;
  }

  .sec-row .sec {
    flex: 1;
    min-width: 0;
  }

  /* 38px kept clear for the filter button, as on every first section line (DesktopSidebar). */
  .clear-all {
    margin-right: 38px;
    padding: 1px 6px;
    border: 0;
    border-radius: 4px;
    background: transparent;
    color: var(--text-muted);
    font-family: inherit;
    font-size: var(--fs-meta);
    cursor: pointer;
  }

  .show-hidden {
    padding: 0;
    border: 0;
    background: none;
    color: var(--text-primary);
    font: inherit;
    text-decoration: underline;
    cursor: pointer;
  }

  .show-hidden:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }

  .clear {
    position: absolute;
    top: 3px;
    right: 3px;
    z-index: 1;
    display: grid;
    place-items: center;
    width: 24px;
    height: 24px;
    padding: 0;
    border: 0;
    border-radius: 4px;
    background: transparent;
    color: var(--text-muted);
    cursor: pointer;
  }

  .clear:hover,
  .clear-all:hover {
    background: var(--surface-hover);
    color: var(--text-primary);
  }

  .clear:focus-visible,
  .clear-all:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -1px;
  }

  .body.clearable {
    padding-right: 30px;
  }

  @media (pointer: coarse) {
    .clear {
      top: 0;
      right: 0;
      width: 44px;
      height: 44px;
    }

    .clear-all {
      min-height: 44px;
      padding: 0 12px;
    }

    .body.clearable {
      padding-right: 46px;
    }
  }

  .ignored {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 2px 8px;
    color: var(--text-muted);
  }

  .ignored .t {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .ignored .open {
    flex: 1;
    padding: 0;
    border: 0;
    background: none;
    color: var(--text-primary);
    font: inherit;
    text-align: left;
    cursor: pointer;
  }

  .ignored .back {
    flex: none;
  }

  .sec .n {
    font-weight: 400;
    font-variant-numeric: tabular-nums;
  }

  .sec .line {
    flex: 1;
    height: 1px;
    background: var(--border);
  }

  .fold {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 0;
    border: 0;
    background: none;
    color: inherit;
    font: inherit;
    cursor: pointer;
  }

  .fold:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 2px;
    border-radius: 2px;
  }

  .chev {
    display: grid;
    transition: transform 0.1s;
  }

  .chev.open {
    transform: rotate(90deg);
  }

  .card {
    position: relative;
    border: 1px solid var(--border);
    border-radius: 6px;
    background: var(--surface-raised);
    outline: none;
  }

  .card:focus-visible,
  .row:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }

  .body {
    display: flex;
    gap: 6px;
    padding: 6px 8px;
    cursor: pointer;
    border-radius: 6px 6px 0 0;
  }

  .body:hover,
  .row:hover {
    background: var(--rail-hover);
  }

  /* The card's context line on that background: --text-subtle there measured 4.1:1 on the light theme. */
  .body:hover :global(.m),
  .row:hover :global(.m) {
    color: var(--rail-meta-front);
  }

  /* The buttons take a second line when the text is large or the list narrow: one that is cut off can't be pressed. */
  .foot {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: flex-end;
    gap: 6px;
    padding: 0 8px 6px 36px; /* the text column: the body's 8, the 22 px mark and its 6 px gap */
  }

  .status {
    flex: 1 1 auto;
    min-width: 0;
    font-size: var(--fs-meta);
    color: var(--text-muted);
    font-variant-numeric: tabular-nums;
  }

  .act {
    margin-left: auto;
    padding: 2px 10px;
    border-radius: 4px;
    border: 1px solid var(--border);
    background: var(--surface-overlay);
    color: var(--text-primary);
    font-family: inherit;
    font-size: var(--fs-meta);
    cursor: pointer;
    white-space: nowrap;
  }

  .act:hover {
    background: var(--surface-hover);
  }

  .act:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }

  /* A card with several buttons keeps them together at the right: only the first is pushed. */
  .act ~ .act {
    margin-left: 0;
  }

  .act.quiet {
    background: transparent;
    color: var(--text-muted);
  }

  /* The way to the question on the card: after the question itself, the first thing to see. */
  .act.answer {
    padding: 3px 12px;
    border-color: var(--accent-orange);
    font-weight: 600;
  }

  /* A finger needs the same height here as for Clear; the body keeps Clear's square off the buttons under it. */
  @media (pointer: coarse) {
    .foot .act {
      min-height: 44px;
    }

    .body.clearable {
      min-height: 44px;
    }
  }

  .act.small {
    align-self: center;
    padding: 1px 8px;
  }

  .row {
    display: flex;
    align-items: flex-start;
    gap: 6px;
    min-height: 40px;
    padding: 4px 6px;
    border-radius: 4px;
    cursor: pointer;
    outline: none;
  }

  /* Its X stands in the corner, as on a card. */
  .row.clearable {
    position: relative;
    padding-right: 30px;
  }

  @media (pointer: coarse) {
    .row.clearable {
      min-height: 44px;
      padding-right: 46px;
    }
  }

  /* A kind tile with the state orb as its corner badge: what it is, then how it is. */
  .lead {
    flex: none;
    position: relative;
    width: 22px;
    height: 22px;
    margin-top: 1px;
  }

  .kind {
    position: absolute;
    inset: 0 2px 2px 0;
    display: grid;
    place-items: center;
    border-radius: 5px;
    color: var(--text-muted);
    background: color-mix(in srgb, currentColor 10%, transparent);
  }

  .lead[data-s='needs'] .kind { color: var(--st-needs); }
  .lead[data-s='working'] .kind,
  .lead[data-s='running'] .kind { color: var(--st-working); }
  .lead[data-s='stalled'] .kind { color: var(--st-stalled); }
  .lead[data-s='fail'] .kind { color: var(--st-error); }
  .lead[data-s='done'] .kind { color: var(--st-done); }

  .badge {
    position: absolute;
    right: -1px;
    bottom: -1px;
    display: grid;
    place-items: center;
    width: 12px;
    height: 12px;
    border-radius: 50%;
    background: var(--surface-raised);
  }

  .row .badge { background: var(--rail-bg); }
  .row:hover .badge { background: var(--rail-hover); }

  .tx {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
    gap: 1px;
    font-size: var(--fs-meta);
    line-height: 1.35;
    color: var(--text-primary);
  }

  .l1 {
    display: flex;
    align-items: baseline;
    gap: 6px;
    min-width: 0;
  }

  .t {
    flex: 0 1 auto;
    min-width: 0;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }

  /* A terminal card's context line (project · agent · host): under the name, in the muted colour. No opacity: on a light card it left the text at 3.5:1. */
  .ctx {
    display: flex;
    align-items: baseline;
    gap: 6px;
    min-width: 0;
  }

  /* The host, said only when it tells the user something: once, compact, by its alias. */
  .host-chip {
    flex: none;
    padding: 0 5px;
    border-radius: 4px;
    border: 1px solid var(--border);
    font-size: 0.92em;
    line-height: 1.3;
    white-space: nowrap;
  }

  .age {
    flex: none;
    margin-left: auto;
    color: var(--text-muted);
    font-variant-numeric: tabular-nums;
  }

  .l1 :global(.count-mark) { margin: -1px 0 -1px auto; }
  .l1 :global(.count-mark + .age) { margin-left: 0; }

  .host-line {
    color: var(--text-muted);
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }

  .zero {
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 4px;
    padding: 24px 16px;
    text-align: center;
    color: var(--text-muted);
    font-size: var(--fs-meta);
  }

  .zero-mark {
    display: grid;
    color: var(--st-done);
  }

  .zero-title {
    color: var(--text-primary);
    font-weight: 600;
  }

  .zero-sub {
    max-width: 24ch;
  }

  /* The question itself, under the card's state line: two lines at most, in the body text colour. */
  .ask {
    display: -webkit-box;
    -webkit-line-clamp: 2;
    line-clamp: 2;
    -webkit-box-orient: vertical;
    overflow: hidden;
    margin-top: 2px;
    font-size: var(--fs-meta);
    font-weight: 600;
    line-height: 1.4;
    color: var(--text-primary);
  }
</style>
