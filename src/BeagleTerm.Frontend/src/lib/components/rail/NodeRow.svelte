<script lang="ts" module>
  import { LEAF_ORB } from '$lib/utils/rail-nodes';

  /** A leaf's orb (§7.5): the shared map, so the row, the Inbox and the tile agree. */
  export const ORB_OF = LEAF_ORB;
</script>

<script lang="ts">
  /**
   * One child row under a desktop (spec v11 §4.1, §7.4): a process, an inline terminal or command
   * turn, an agent chat, or a task. Level 2 of the "Open desktops" tree (§5.3).
   *
   * A quiet child is one 26px line — its kind's glyph, the title, the age. Anything else leads
   * with its orb and carries a meta line led by the state word, so "needs you" and "can't verify"
   * are read before the title's details. A shell whose last command failed says so
   * ("last command failed · exit 1") until its next command starts.
   *
   * No focusable descendants (§5.3) and no key handling of its own: the tree owns the keys and
   * the roving tab stop, this row only renders `tabindex` from `tabStop`.
   */
  import type { RailNode } from '$lib/utils/rail-nodes';
  import { untrack, type Snippet } from 'svelte';
  import {
    IN_BACKGROUND_WORD,
    LEAF_TONE,
    stalledWord,
    STATUS_WORD,
    isStalled,
    lastFailurePhrases,
    liveLeafOrb,
    lostReason,
    nodeAccessibleName,
    programAccessibleName,
    nodeSince,
    shortAge
  } from '$lib/utils/rail-nodes';
  import { inBackgroundOf, quietOf } from '$lib/stores/rail.svelte';
  import StateOrb from './StateOrb.svelte';
  import ConsoleIcon from '../ConsoleIcon.svelte';
  import { consoleConnecting, consoleMachine, isConsole } from '$lib/stores/console-identity';
  import MetaLine, { type MetaPhrase } from './MetaLine.svelte';
  import ActivityBadges from '../ActivityBadges.svelte';
  import { badgeText, type OwnedBadge } from '$lib/terminal/activity-badges';
  import { branchWorthSaying, lineDetail, stateText, type ProcessLine, type StateLine } from '$lib/utils/process-line';
  import { projectFace } from '$lib/utils/project-face';
  import RailName from './RailName.svelte';
  import { hasWide, type RailRoom } from '$lib/utils/rail-fit';
  import HostTag from './HostTag.svelte';
  import RailIcon, { type RailIconName } from './rail-icons.svelte';
  import type { DesktopProcess } from '$lib/types/desktop';
  import type { AgentChatSlot } from '$lib/stores/desktop-overlay.svelte';
  import { daemonTerminalName } from '$lib/stores/process-title';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { daemonProjectName, processCwdDisplay, processHoverRows, processIdentity, processRingState, processRowName, rowFolder } from '$lib/stores/process-identity';
  import { createHoverCard } from '$lib/utils/hover-card.svelte';
  import DockHoverCard from '../DockHoverCard.svelte';
  import ActivityAge from '../ActivityAge.svelte';
  import { settleHeight } from '$lib/actions/settle-height';
  import CountMark from '../marks/CountMark.svelte';
  import { markHoverRows } from '$lib/utils/dock-tile';
  import { processMessages } from '$lib/stores/process-messages.svelte';
  import { openMessages } from '$lib/stores/terminal-marks';
  import { unreadWords } from '$lib/utils/unread-messages';

  /**
   * How long a row keeps a line for the place the daemon has not named yet, while that place is still on its way (a
   * host's listing for a PTY, the session's connect for a PowerShell tab). Past this, a row nothing named gives the
   * line back (animated).
   */
  const PLACE_WAIT_MS = 5000;

  interface Props {
    node: RailNode;
    /** Epoch ms the ages are measured against (the rail's shared clock). */
    now: number;
    /** This row holds the tree's one tab stop. */
    tabStop: boolean;
    posinset: number;
    setsize: number;
    onActivate: (node: RailNode) => void;
    /** Tree depth: 2 under a desktop (Desktops); 2 or 3 under a project/checkout (Projects). */
    level?: number;
    /** A trailing breadcrumb (Projects: the desktop's name, §6.3), shown whole or not at all. */
    crumb?: string;
    /**
     * The desktop process this row presents, when it presents one (a process, or a chat that is
     * a desktop process): what the menu, the middle-click close and the rename act on. The rail
     * is where processes are managed — the process taskbar that used to do this is gone.
     */
    processId?: string;
    /** The presented process's type (`powershell`, `pty`, `agent`), for its row's markers. */
    processType?: string;
    /** The presented process is its desktop's foreground one: the row is marked as in front. */
    foreground?: boolean;
    onContextMenu?: (e: MouseEvent) => void;
    /** Middle-click: what a tab's middle-click did. */
    onClose?: () => void;
    /** The row's title is being edited (Rename in its menu, or F2). */
    renaming?: boolean;
    /** The new name; nothing is called for an empty or unchanged one. */
    onRename?: (name: string) => void;
    /** The edit ended, committed or not. */
    onRenameDone?: () => void;
    /** A press on the row: the tree decides whether it becomes a drag (utils/pointer-drag.ts). */
    onPressDrag?: (e: PointerEvent) => void;
    /** Where the row is being dragged to, relative to its place; null while it is not. */
    dragOffset?: { x: number; y: number } | null;
    /** Just dropped somewhere it could not go: it animates back instead of jumping. */
    settling?: boolean;
    /**
     * The presented process itself, for its identity (process-identity.ts — the dock card's): an
     * agent in it — the daemon's word, or the chat it presents — leads the row with the agent's
     * mark, the project and `branch · task`, and hovering the row shows the dock's details card.
     */
    process?: DesktopProcess;
    /** The chat an `agent` process presents. */
    chat?: AgentChatSlot;
    /** A command is in flight on the presented process (for the details card's state). */
    executing?: boolean;
    /** The desktop the row is under, for the details card. */
    desktopName?: string;
    /** Status badges this terminal's program set (activity-badges.ts). Never attention. */
    badges?: OwnedBadge[];
    /**
     * How the Desktops tree says a program (process-line.ts): its project, what it is about, and what it is doing. One
     * line, so a dozen fit; two for the one that needs the user, whose words are never cut, and for a row with more to
     * say (another machine, a failure). Absent (the Projects lens, a task): the row's older two lines.
     */
    line?: ProcessLine | null;
    /** What it is doing; null for a shell at its prompt. */
    stateSaid?: StateLine | null;
    /** The title sits beside the project instead of on its own line: the list is out of height (rail-fit.ts). */
    oneLine?: boolean;
    /** Whether a second line is held for a place that is no title: the tree counts it when it fits the rows. */
    onHoldsLine?: (holds: boolean) => void;
    /** It held that line when it was last drawn, before its desktop was folded: it holds it again. */
    heldLine?: boolean;
    /** Say which agent works there: it is not the one most of the desktop's programs run. */
    sayAgent?: boolean;
    /** What tells it from another row that reads the same. */
    twin?: string;
    /** Buttons at the row's end — an ended process's Resume and Dismiss (EndedTileActions). */
    actions?: Snippet;
    /** What the list's width has room for in a `line` row (rail-fit.ts). */
    room?: RailRoom;
  }

  let {
    node, now, tabStop, posinset, setsize, onActivate, level = 2, crumb,
    processId, processType, foreground = false, onContextMenu, onClose, renaming = false, onRename, onRenameDone,
    onPressDrag, dragOffset = null, settling = false, process, chat, executing = false, desktopName, badges = [], actions,
    line = null, stateSaid = null, oneLine = false, twin, sayAgent = false, room = 'all', onHoldsLine, heldLine = false
  }: Props = $props();

  // ── Who it is (the dock card's derivation, process-identity.ts) ────────────────────────────
  // Only an agent changes the row: telling agents apart is what the identity is for, while a
  // shell or a program keeps the name it has always shown (and that Rename edits).
  const consoleRow = $derived(!!process && node.kind === 'process' && isConsole(process) ? process : null);
  const identity = $derived(process ? processIdentity(process, chat) : null);
  const who = $derived(identity?.agent ? identity : null);
  // A terminal named only after its command line leads with its project, as its pane title does
  // (an alias such as `cdsp` hides that it runs an agent, so `who` alone cannot name it).
  // An inline terminal in a shell's transcript (`claude --continue` typed at a prompt) has no process
  // of its own: the daemon's project for where it started names it, with its command line below.
  const placeName = $derived(
    !who && process ? processRowName(process, chat)
      // …unless the daemon has named it: then its title already is that name (rail-nodes).
      : node.kind === 'terminal' && node.pty ? (node.activityId && processActivity.nameOf(node.activityId) ? null : daemonProjectName(node.activityId))
      : null
  );
  // An agent the daemon has named (docs/design/terminal-names.md) leads with that name — the one its pane header,
  // Inbox card and phone card show — and its project and branch move to the line under it.
  const daemonNamed = $derived(who && process ? daemonTerminalName(process) : undefined);
  const title = $derived(daemonNamed ?? (who ? who.lead : placeName ?? node.title));
  // Where a terminal that is not an agent works: project · branch, else its folder — what tells one shell from
  // another, read by the daemon from where the terminal is now. An agent's who-line says the same for it.
  const placeLine = $derived.by(() => {
    // The console says the machine its next command runs on; the prompt at its foot says the folder and branch.
    if (consoleRow) return consoleMachine(consoleRow)?.label ?? null;
    if (who || !(node.kind === 'terminal' || node.kind === 'process')) return null;
    const place = processActivity.placeOf(node.activityId);
    if (!place) return null;
    if (place.project) {
      // `project ⎇ branch`, as the tile header writes it.
      const name = place.project.name === title ? null : place.project.name;
      const branch = place.project.branch ? `⎇ ${place.project.branch}` : null;
      const parts = [name, branch].filter(Boolean);
      // Moving to another project that has not held 5 s yet: the line already says where, the tree has not moved.
      return parts.length ? `${place.moving ? '→ ' : ''}${parts.join(' ')}` : null;
    }
    return place.folder && place.folder !== title ? place.folder : null;
  });
  // A live terminal the daemon will describe: until its listing names where it works, the row keeps the line that
  // place will fill, so the row is two lines from its first paint instead of growing when the place lands — every
  // shell row growing on its own, a moment apart, was the rail's stutter.
  let placeGrace = $state(true);
  $effect(() => {
    const t = setTimeout(() => { placeGrace = false; }, PLACE_WAIT_MS);
    return () => clearTimeout(t);
  });
  const whoLine = $derived(
    !who ? ''
      : daemonNamed ? [who.lead, who.branch, who.task !== daemonNamed ? who.task : null].filter(Boolean).join(' · ')
      : [who.branch, who.task].filter(Boolean).join(' · ')
  );

  // ── The details card (the dock's, hover-card.svelte.ts) ────────────────────────────────────
  let rowEl = $state<HTMLElement | undefined>(undefined);
  // Brief first (the why-line at ~100 ms), the whole card once the pointer rests.
  const hover = createHoverCard(() => rowEl, 'rail-hover', { brief: true });
  /** Is it stuck, and on what — the daemon's answer (ActivityWhy) for a terminal row. */
  const why = $derived('activityId' in node && node.activityId ? processActivity.get(node.activityId)?.why : undefined);
  // A press may become a drag, a rename puts a field in the row: no card over either.
  $effect(() => {
    if (dragOffset || renaming) hover.cancel();
  });
  const ringState = $derived(who && process ? processRingState(process, { chat, executing }) : 'ready');
  /** Messages this terminal's agent has not read (the daemon's count). */
  const unread = $derived(processMessages.unread('activityId' in node ? node.activityId : null));
  const hoverRows = $derived(
    hover.open && who && process ? [...processHoverRows(process, { identity: who, state: ringState, chat, desktopName }), ...markHoverRows({ unread })] : []
  );
  function onFocusIn(e: FocusEvent) {
    // Keyboard focus only (the tree's arrows): a click focuses the row too.
    if (who && e.target === rowEl && rowEl?.matches(':focus-visible')) hover.enter('focus');
  }

  let renameValue = $state('');
  let renameInput = $state<HTMLInputElement | undefined>();
  $effect(() => {
    if (!renaming) return;
    renameValue = node.title;
    queueMicrotask(() => { renameInput?.focus(); renameInput?.select(); });
  });

  // One end per edit: Enter commits, Escape cancels, and the blur that either causes is ignored.
  let ended = false;
  $effect(() => { if (renaming) ended = false; });
  function endRename(commit: boolean) {
    if (ended) return;
    ended = true;
    const name = renameValue.trim();
    if (commit && name && name !== node.title) onRename?.(name);
    onRenameDone?.();
  }

  // Stalled is drawn, not stored (§2.4): the daemon decides it for a terminal (ActivityQuiet), the chat for itself.
  const quiet = $derived(quietOf(node, now));
  const stalled = $derived(isStalled(node.status, quiet));
  // Its turn is over and it waits on work it started: the background orb, as the Inbox draws it.
  const inBackground = $derived(inBackgroundOf(node));
  const orb = $derived(inBackground ? 'background' : liveLeafOrb(node.status, quiet));
  const glyph = $derived<RailIconName>(
    node.kind === 'agent' ? 'agent'
      : node.kind === 'task' ? 'task'
      : (node.kind === 'process' && node.tile) || (node.kind === 'terminal' && node.pty) ? 'tty'
      : 'shell'
  );
  const since = $derived(nodeSince(node));
  const age = $derived(since !== undefined ? shortAge(since, now) : null);
  const failure = $derived(lastFailurePhrases(node));

  // A row whose terminal is not running — ended, lost with its daemon, its host down, or not
  // verifiable — says where it ran, as its tile header does (`~/work/client/x`): its screen is gone
  // or stale, and the directory is what tells one `cdsp -c` from another. From the row's record
  // (processCwdDisplay), so it is there after a reload. A live row has its pane for that.
  const notRunning = $derived(node.status === 'lost' || node.status === 'exited'
    || node.status === 'disconnected' || node.status === 'unverified');
  const where = $derived(notRunning && process ? processCwdDisplay(process, chat) : null);

  const awaitsPlace = $derived.by(() => {
    // Nothing to wait for once the row says where it works: its project, or an older row's who-line.
    if (consoleRow || !placeGrace || notRunning || (line ? line.leadIsProject : whoLine)) return false;
    // Only where a place is still on its way: a PTY the daemon lists (an inline terminal, a terminal tile) while a
    // host's listing is still to come; a PowerShell tab until its session connects, whose reply carries the shell's
    // place (terminal-places noteShell). Nothing for a terminal started after either: no place is coming then.
    if (node.kind === 'terminal') { if (!node.pty || !processActivity.placesPending()) return false; }
    else if (node.kind === 'process') {
      if (node.tile) { if (!processActivity.placesPending()) return false; }
      else if (processType !== 'powershell' || !process || process.sessionId) return false;
    } else return false;
    return !!node.activityId && processActivity.placeOf(node.activityId) === undefined;
  });


  const phrases = $derived.by<MetaPhrase[]>(() => {
    const out: MetaPhrase[] = [];
    if (awaitsPlace) out.push({ key: 'place', text: '', skeleton: true });
    // Where it works first (project · branch, or its folder), then its state: the row's own line says what it is about,
    // and its host only when that is another computer than its desktop's (rail-nodes).
    if (who && whoLine && !failure.length) out.push({ key: 'who', text: whoLine, title: whoLine, elide: true });
    if (placeLine) out.push({ key: 'place', text: placeLine, title: placeLine, elide: true });
    const word = inBackground ? IN_BACKGROUND_WORD : stalled && quiet ? stalledWord(quiet, now) : STATUS_WORD[node.status];
    if (word) {
      const state: MetaPhrase = { key: 'state', text: word, tone: LEAF_TONE[node.status], ...(stalled && quiet?.why ? { title: `${word}, and ${quiet.why}` } : {}) };
      // The state word leads the line (core-state UI, Decision 7): the rail is narrow and the line drops phrases from
      // its end, so the fact that matters most comes first — `needs you · beagle-term ⎇ fix/inbox-reconnect`. A
      // quiet row (gone quiet while working) leads with its place instead.
      if (stalled) out.push(state);
      else out.unshift(state);
    }
    const why = lostReason(node);
    if (why) out.push({ key: 'why', text: why });
    failure.forEach((text, i) => out.push({ key: `fail${i}`, text, tone: i === 0 ? 'err' : undefined }));
    // Ahead of the command line: the line drops phrases from the end when the rail is narrow, and
    // for a terminal that is not running the directory is shown nowhere else in the rail.
    if (where) out.push({ key: 'cwd', text: where.text, title: where.raw, elide: true });
    if (who) {
      if (whoLine && failure.length) out.push({ key: 'who', text: whoLine, title: whoLine, elide: true });
    } else if (placeName) out.push({ key: 'detail', text: node.title, title: node.title, elide: true });
    else if (node.detail) out.push({ key: 'detail', text: node.detail, title: node.detail, elide: true });
    if (crumb) out.push({ key: 'crumb', text: crumb, title: crumb });
    return out;
  });
  const badgeWords = $derived(badges.map((b) => `, ${badgeText(b)}`).join('') + (unread ? `, ${unreadWords(unread)}` : ''));
  // A quiet row with nothing to add is one line; a host tag or a failure earns the second.
  const face = $derived(line?.leadIsProject ? projectFace(line.lead) : null);
  const needsYou = $derived(stateSaid?.tone === 'needs');
  const detail = $derived(line ? lineDetail(line, twin) : null);
  /** Beside a title when there is room for all of it, as on the dock's card. */
  const sideBranch = $derived(line && detail && !detail.isBranch && !detail.beside ? branchWorthSaying(line.branch) : null);
  /** A title that is cut is whole in its tooltip; the command is in the details card. */
  const wholeDetail = $derived([detail?.text, detail?.beside ?? sideBranch].filter(Boolean).join(' · '));
  const hasDetail = $derived(!!(detail?.text || detail?.beside));
  /** The name has the row to itself, and the rest what it leaves. The row's height comes from `room` and `oneLine`, never from a state. */
  const narrow = $derived(!!line && room !== 'all');
  const folded = $derived(oneLine && !narrow);
  /** The project is still to come: it takes the first line, and what is there now the second, which is kept for it. */
  const awaitsProject = $derived(!!line && !line.leadIsProject && !hasDetail && awaitsPlace);
  let keptLine = $state(untrack(() => heldLine));
  $effect(() => { if (awaitsProject) keptLine = true; });
  /** It leads with no project after all (the home folder is none, or its own name says it): the line that was kept says its folder, rather than going again. */
  const noProject = $derived(keptLine && !!line && !line.leadIsProject && !hasDetail && !notRunning
    && 'activityId' in node && !!node.activityId && processActivity.placeOf(node.activityId) !== undefined);
  const holdsLine = $derived(awaitsProject || noProject);
  $effect(() => { const holds = holdsLine; untrack(() => onHoldsLine?.(holds)); });
  const reserved = $derived(holdsLine && !narrow && !folded);
  const folder = $derived(noProject && 'activityId' in node && node.activityId ? rowFolder(node.activityId, process) : null);
  /** The last line of a `line` row: only what the others do not say. */
  const extra = $derived(phrases.filter((p) => p.key === 'why' || p.key === 'cwd' || p.key.startsWith('fail')));
  const more = $derived(narrow ? [] : extra);
  /** The state in full, for the hover: a long name can leave its words no room at any width. With what a narrow row leaves out. */
  const wholeState = $derived([stateSaid ? stateText(stateSaid) : null, stateSaid?.estimate,
    ...(narrow ? [...extra.map((p) => p.text), ...badges.map(badgeText)] : [])].filter(Boolean).join(' · '));
  /** The words of a `line` row as drawn: the state is beside the project, and the title under both unless it has no line of its own. */
  const shownWords = $derived.by(() => {
    if (!line) return [];
    const state = stateSaid ? stateText(stateSaid) : null;
    const title = [detail?.text, detail?.beside];
    return [line.lead, ...(folded ? [...title, state] : [state, ...title, sideBranch]), node.hostLabel, ...extra.map((p) => p.text)];
  });
  // An ended row always says so: "ended" is the whole difference from a quiet one.
  const isEnded = $derived(node.status === 'exited' || node.status === 'lost');
  const twoLines = $derived(isEnded || orb !== null || failure.length > 0 || !!node.hostLabel || !!crumb || !!whoLine || !!placeName || !!placeLine || awaitsPlace);
</script>

<!-- svelte-ignore a11y_click_events_have_key_events (the tree owns the keys) -->
<div
  class="node"
  class:two={line ? (hasDetail && !folded) || reserved || more.length > 0 || !!node.hostLabel : twoLines}
  class:line={!!line}
  class:narrow
  class:tall={narrow && room === 'tall'}
  class:needs-you={!!line && needsYou}
  class:ended={isEnded}
  role="treeitem"
  aria-level={level}
  aria-selected={false}
  aria-posinset={posinset}
  aria-setsize={setsize}
  aria-label={line
    ? `${programAccessibleName(node, shownWords, who?.who)}${badgeWords}. Enter to open.`
    : who
    ? `${who.who}: ${who.lead}${whoLine ? `, ${whoLine}` : ''} — ${nodeAccessibleName(node, age)}${badgeWords}`
    : `${nodeAccessibleName(consoleRow ? { ...node, hostLabel: placeLine } : node, age)}${badgeWords}`}
  aria-describedby={hover.open ? hover.id : undefined}
  bind:this={rowEl}
  data-agent={who?.agent}
  class:agent={!!who}
  style:--agent-color={who?.color}
  style:--project-color={face?.color ?? null}
  tabindex={tabStop ? 0 : -1}
  data-row-key={node.key}
  data-kind={node.kind}
  data-status={node.status}
  data-testid={processId ? 'process-row' : undefined}
  data-process-id={processId}
  data-process-type={processType}
  data-foreground={foreground || undefined}
  class:foreground
  class:draggable={!!onPressDrag}
  class:dragging={!!dragOffset}
  class:settling
  style:transform={dragOffset ? `translate(${dragOffset.x}px, ${dragOffset.y}px) scale(1.02)` : null}
  onpointerdown={(e) => { hover.cancel(); if (onPressDrag && !renaming) onPressDrag(e); }}
  onpointerenter={who ? (e) => { if (!renaming) hover.pointerEnter(e); } : undefined}
  onpointerleave={who ? () => hover.leave('anchor') : undefined}
  onfocusin={who ? onFocusIn : undefined}
  onfocusout={who ? () => hover.leave('focus') : undefined}
  aria-current={foreground ? 'true' : undefined}
  onclick={() => { if (!renaming) onActivate(node); }}
  oncontextmenu={onContextMenu ? (e) => { e.preventDefault(); hover.cancel(); onContextMenu(e); } : undefined}
  onauxclick={onClose ? (e) => { if (e.button === 1) { e.preventDefault(); onClose(); } } : undefined}
>
  <span class="lead" class:marked={!!who || !!line || !!consoleRow} title={line ? wholeState || undefined : undefined}>
    {#if consoleRow}
      <ConsoleIcon state={orb} connecting={consoleConnecting(consoleRow)} size={line ? 'calc(22 * var(--px))' : 'calc(16 * var(--px))'} />
    {:else if line}
      <!-- Whose work it is: the project's letters in its colour; its state a badge on it. The agent is in the details card. -->
      <span class="mark tile" class:plain={!face} class:wide={hasWide(face?.mark ?? '')} data-testid="rail-mark" data-mark={face?.mark ?? identity?.mark ?? 'Sh'} aria-hidden="true"></span>
      {#if orb || !notRunning}<span class="badge"><StateOrb state={orb ?? (identity?.agent ? 'idle' : 'shell')} halo={orb === 'needs'} size={10} /></span>{/if}
    {:else if who}
      <!-- Who runs: the agent's mark in its colour (the dock card's), its state a badge on it. -->
      <span class="mark" data-testid="rail-mark" data-mark={who.mark} aria-hidden="true"></span>
      {#if orb}<span class="badge"><StateOrb state={orb} flow={orb === 'working'} halo={orb === 'needs'} size={9} /></span>{/if}
    {:else if orb}
      <StateOrb state={orb} flow={orb === 'working'} halo={orb === 'needs'} />
    {:else}
      <span class="glyph"><RailIcon name={glyph} /></span>
    {/if}
  </span>
  <!-- The text column settles to its new height once, after the details landing together have landed
       (settle-height.ts), instead of stepping the rows below it once per detail. -->
  <span class="tx" use:settleHeight>
    <span class="txi">
    <span class="pair">
    <span class="l1">
      {#if renaming}
        <!-- The one focusable descendant, and only while editing: the tree's keys stand aside for
             a text field (DesktopTree's rule 2). -->
        <input
          bind:this={renameInput}
          class="rename-input"
          type="text"
          aria-label="Process name"
          bind:value={renameValue}
          spellcheck="false"
          onclick={(e) => e.stopPropagation()}
          onkeydown={(e) => {
            if (e.key === 'Enter') { e.preventDefault(); endRename(true); }
            else if (e.key === 'Escape') { e.preventDefault(); endRename(false); }
          }}
          onblur={() => endRename(true)}
        />
      {:else if line}
        <span class="p" data-testid="rail-lead" title={wholeState ? `${line.lead} — ${wholeState}` : line.lead}><RailName name={line.lead} wrap={narrow} /></span>
        {#if who && sayAgent && !narrow && !(hasDetail && folded)}<span class="ag" data-testid="rail-agent" data-mark={who.mark} title={who.who} aria-hidden="true"></span>{/if}
        {#if detail && hasDetail && folded}
          <span class="a" class:branch={detail.isBranch} data-testid="rail-about" title={wholeDetail}>{detail.text ?? ''}{#if detail.beside}<span class="tw">{detail.text ? ' · ' : ''}{detail.beside}</span>{/if}</span>
        {/if}
      {:else}
        <span class="t" data-testid={who ? 'rail-lead' : undefined} title={node.title}>{title}</span>
      {/if}
      {#if unread && 'activityId' in node && node.activityId}
        {@const id = node.activityId}
        <CountMark kind="message" size="small" inert count={unread} label={unreadWords(unread)}
          onopen={(el) => { hover.cancel(); openMessages([id], title, el); }} />
      {/if}
      {#if line}
        {#if !narrow}{@render stateWords()}{/if}
      {:else if (why?.ageFrom !== undefined || why?.ageStyle === 'active') && !notRunning}
        <!-- Since its last sign of life (the daemon's), amber past its "may be stuck" threshold. -->
        <ActivityAge {why} />
      {:else if age}<span class="age">{age}</span>{/if}
    </span>
    {#if line}
      {#if (narrow && stateSaid) || (detail && hasDetail)}{#if !folded}<span class="d2">{#if narrow}{@render stateWords()}{/if}{#if detail && hasDetail}<span class="d2t" class:branch={detail.isBranch} data-testid="rail-about" title={wholeDetail}>{detail.text ?? ''}{#if detail.beside}<span class="tw">{detail.text ? ' · ' : ''}{detail.beside}</span>{/if}</span>{#if sideBranch}<span class="d2b branch">{sideBranch}</span>{/if}{/if}</span>{/if}
      {:else if reserved}<span class="d2">{#if noProject}<span class="d2t" data-testid="rail-about" title={folder}>{folder ?? '\u00a0'}</span>{:else}<span class="wait" aria-hidden="true" data-testid="meta-skeleton"></span>{/if}</span>{/if}
    {/if}
    </span>
    {#if line}
      {#if more.length > 0 || node.hostLabel}<MetaLine phrases={more} lead={node.hostLabel ? hostLead : undefined} />{/if}
    {:else if twoLines}
      <MetaLine phrases={orb === null && !isEnded ? phrases.filter((p) => p.key !== 'state') : phrases} lead={node.hostLabel ? hostLead : undefined} />
    {/if}
    {#if badges.length > 0 && !narrow}
      <ActivityBadges {badges} inert />
    {/if}
    </span>
  </span>
  {#if actions && !renaming}
    <span class="row-actions">{@render actions()}</span>
  {/if}
</div>

{#if hover.open && who}
  <DockHoverCard
    id={hover.id}
    identity={who}
    activity={ringState}
    rows={hoverRows}
    anchor={hover.anchor}
    {why}
    full={hover.full}
    onEnter={() => hover.enter('card')}
    onLeave={() => hover.leave('card')}
  />
{/if}

{#snippet stateWords()}
  {#if stateSaid}<span class="s" data-testid="rail-state" data-tone={stateSaid.tone} title={wholeState}>{stateText(stateSaid)}</span>{/if}
{/snippet}

{#snippet hostLead()}
  {#if node.hostLabel}
    <HostTag label={node.hostLabel} title={`on ${node.hostLabel}`} />
  {/if}
{/snippet}

<style>
  .rename-input {
    flex: 1;
    min-width: 0;
    font: inherit;
    color: var(--text-primary);
    background: var(--bg-primary);
    border: 1px solid var(--accent, var(--border-color));
    border-radius: 3px;
    padding: 0 4px;
  }

  /* Ended: what it was stays legible, dimmed so it does not read as running work. */
  .node.ended .tx {
    opacity: 0.7;
  }

  .row-actions {
    display: inline-flex;
    align-self: center;
    margin-left: auto;
    flex-shrink: 0;
  }

  /* A row that can be dragged to another desktop must not select its text on the way. */
  .node.draggable {
    -webkit-user-select: none;
    user-select: none;
  }

  /* Lifted: it follows the pointer above the rows it passes, toward a desktop to drop on. */
  .node.dragging {
    z-index: 10;
    cursor: grabbing;
    background: var(--surface-base, var(--bg-secondary));
    box-shadow: 0 8px 22px rgba(0, 0, 0, 0.35), 0 0 0 1px var(--accent, #4a9eff);
  }

  .node.settling {
    transition: transform 0.2s cubic-bezier(0.2, 0.8, 0.2, 1), box-shadow 0.2s ease;
  }

  @media (prefers-reduced-motion: reduce) {
    .node.settling { transition: none; }
  }

  /* The process in front on its desktop: what a taskbar's active tab used to say. */
  .node.foreground {
    background: var(--bg-hover, var(--bg-tertiary));
  }

  /* Its meta line on that background: --text-subtle there measured 3.8:1 (axe, the UX gallery), under AA's 4.5:1
     for text this small. Lifted toward the title colour, it stays the quieter line and passes. */
  .node.foreground :global(.m) {
    color: var(--rail-meta-front);
  }

  .node {
    position: relative;
    display: flex;
    align-items: flex-start;
    gap: 6px;
    min-height: 26px;
    margin: 0 6px 0 0;
    padding: 4px 6px;
    border-radius: 4px;
    cursor: pointer;
    font-size: var(--fs-meta);
    line-height: 1.35;
    color: var(--text-primary);
    outline: none;
  }

  /* A two-line row's height is its text column's (below), so a row that gains its second line late grows inside
     the settling box rather than past it. */
  .node.two .txi {
    min-height: 32px;
  }

  .node:hover {
    background: var(--rail-hover);
  }

  .node:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }

  .lead {
    flex: none;
    width: 14px;
    height: 18px;
    display: grid;
    place-items: center;
  }

  /* An agent's row: the dock card's mark tile, a touch larger than a glyph, its state a corner badge. */
  .lead.marked {
    position: relative;
    width: calc(16 * var(--px));
    height: calc(16 * var(--px));
    margin-top: 1px;
  }

  /* The tiles grow with their letters. */
  .mark {
    width: calc(16 * var(--px));
    height: calc(16 * var(--px));
    border-radius: 4px;
    display: grid;
    place-items: center;
    color: var(--agent-color, var(--text-muted));
    background: color-mix(in srgb, var(--agent-color, var(--text-muted)) 18%, transparent);
    box-shadow: inset 0 0 0 1px color-mix(in srgb, var(--agent-color, var(--text-muted)) 45%, transparent);
  }

  .mark::before {
    content: attr(data-mark);
    font-size: calc(8.5 * var(--px));
    font-weight: 700;
    letter-spacing: -0.02em;
    line-height: 1;
  }

  /* ── A program's row (`line`): the project first, one line ─────────────────────────────────── */
  .node.line { gap: 11px; padding: 4px 8px 4px 6px; font-size: var(--fs-title); }
  .node.line .lead.marked { width: calc(22 * var(--px)); height: calc(22 * var(--px)); margin-top: -1px; }
  /* Clear of the letters: it sits on the tile's corner, not on it. */
  .node.line .badge { right: -6px; bottom: -6px; }
  .node.line .badge :global(.orb) { width: calc(10 * var(--px)); height: calc(10 * var(--px)); }
  .mark.tile {
    width: calc(22 * var(--px));
    height: calc(22 * var(--px));
    border-radius: 5px;
    color: var(--text-primary);
    background: color-mix(in srgb, var(--project-color, var(--text-muted)) 28%, var(--rail-bg));
    box-shadow: inset 0 0 0 1px color-mix(in srgb, var(--project-color, var(--text-muted)) 60%, transparent);
  }
  .mark.tile::before { font-size: calc(9.5 * var(--px)); }
  .mark.tile.plain { color: var(--text-muted); }
  .node.line.two .txi { min-height: 0; }
  /* The name gives way last: what is beside it is cut first. */
  .p {
    flex: 0 1 auto;
    min-width: 0;
    font-weight: 650;
  }
  .a {
    flex: 1 1 0;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-size: var(--fs-meta);
    color: var(--text-muted);
  }
  .tw { color: var(--text-subtle); }
  .s {
    flex: 0 100 auto;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    margin-left: auto;
    font-size: var(--fs-label);
    font-variant-numeric: tabular-nums;
    white-space: nowrap;
    color: var(--text-muted);
  }
  .s[data-tone='needs'] { color: var(--tx-needs); font-weight: 600; }
  /* The whole title, on its own line. With its gap it is `secondLinePx` tall (rail-fit.ts). */
  .d2 {
    flex: none;
    height: calc(16 * var(--px));
    line-height: calc(16 * var(--px));
    font-size: var(--fs-meta);
    color: var(--text-muted);
    display: flex;
    flex-wrap: wrap; /* a branch that does not fit goes to a second line, which is not shown */
    column-gap: 8px;
    overflow: hidden;
    white-space: nowrap;
  }
  .d2b { color: var(--text-subtle); }
  .wait { align-self: center; width: 7.5em; max-width: 100%; height: 0.7em; border-radius: 3px; background: color-mix(in srgb, var(--text-subtle) 22%, transparent); }
  .d2t { flex: 0 1 auto; max-width: 100%; min-width: 0; overflow: hidden; text-overflow: ellipsis; }
  .branch::before { content: '⎇ '; opacity: 0.8; }
  /* Who works there, as on the dock's tile: small and neutral. */
  .ag {
    flex: none;
    align-self: center;
    padding: 0 3px;
    border: 1px solid var(--border);
    border-radius: 4px;
    font-size: calc(9 * var(--px));
    line-height: calc(12 * var(--px));
    font-weight: 600;
    color: var(--text-subtle);
  }
  .ag::before { content: attr(data-mark); }
  /* The muted grey is too faint on a row with a background of its own. */
  .node.needs-you .d2, .node.needs-you .d2b, .node.needs-you .a, .node.needs-you .s:not([data-tone='needs']),
  .node.foreground .d2, .node.foreground .d2b, .node.foreground .a, .node.foreground .s:not([data-tone='needs']) { color: var(--text-primary); }
  /* The one that needs the user: the only tinted row, the only bar. */
  .node.needs-you {
    background: color-mix(in srgb, var(--st-needs) 12%, var(--rail-bg));
    box-shadow: inset 3px 0 0 var(--st-needs);
  }

  /* ── A narrow list (rail-fit.ts): every row has two lines, whatever its state ───────────────── */
  .node.narrow .pair {
    height: calc(2.7 * var(--fs-title)); /* two lines of the name */
    overflow: hidden;
  }
  /* A name too long for one line takes the second, and what was there is out of the box. */
  .node.narrow .l1 { flex: none; }
  .node.narrow .s { flex: 0 1 auto; margin-left: 0; }
  /* Beside the state when there is room for some words of it, else not at all. */
  .node.narrow .d2t { flex: 1 1 10ch; }
  .node.narrow .d2b { display: none; }
  /* An ended row's buttons take no room from its name. */
  .node.narrow .row-actions {
    position: absolute;
    right: 4px;
    bottom: 4px;
    border-radius: 4px;
    background: var(--rail-bg);
    opacity: 0;
    pointer-events: none;
  }
  .node.narrow:hover .row-actions, .node.narrow:focus-visible .row-actions, .node.narrow .row-actions:focus-within { opacity: 1; pointer-events: auto; }
  .node.tall { gap: 7px; margin-right: 0; padding: 4px 3px 4px 4px; }
  .node.tall .lead.marked, .node.tall .mark.tile { width: max(22px, calc(13 * var(--px))); height: max(22px, calc(13 * var(--px))); }
  .node.tall .mark.tile::before { font-size: min(calc(9.5 * var(--px)), max(12px, calc(6 * var(--px)))); }
  .node.tall .mark.tile.wide::before { font-size: min(calc(9.5 * var(--px)), max(10px, calc(6 * var(--px)))); }
  .node.tall .badge :global(.orb) { width: min(calc(10 * var(--px)), 16px); height: min(calc(10 * var(--px)), 16px); }
  .node.tall .l1 :global(.count-mark) { position: absolute; left: 2px; bottom: 2px; gap: 1px; padding: 0 2px; font-size: min(calc(11 * var(--px)), 14px); }

  .badge {
    position: absolute;
    right: -4px;
    bottom: -4px;
    display: grid;
    border-radius: 50%;
    background: var(--rail-bg, var(--bg-secondary));
    padding: 1px;
  }

  .glyph {
    display: grid;
    color: var(--text-muted);
  }

  .tx {
    flex: 1;
    min-width: 0;
    display: block;
  }

  .txi, .pair {
    min-width: 0;
    display: flex;
    flex-direction: column;
    gap: 1px;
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
    font-family: var(--font-mono, inherit);
  }

  .age {
    flex: none;
    margin-left: auto;
    color: var(--text-muted);
    font-variant-numeric: tabular-nums;
  }

  /* At the line's end, before the age: the title gives way, and nothing else moves when it comes or goes. */
  .l1 :global(.count-mark) { margin: -1px 0 -1px auto; }
  .l1 :global(.count-mark + .age) { margin-left: 0; }
</style>
