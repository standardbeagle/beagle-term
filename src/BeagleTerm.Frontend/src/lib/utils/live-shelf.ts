/**
 * The live shelf: a one-line stub, pinned at the top of a pane, for each live thing the pane owns
 * that has scrolled out of its viewport (a running block, an inline terminal) or is not on screen
 * at all (an agent chat that is working or waiting on the user). It exists so that work which is
 * still happening is never lost to the scroll.
 *
 * Everything here is pure: which items are live, the order they appear in, the "+N" overflow, the
 * last output line and the elapsed-time label. The component (LiveShelf.svelte) supplies the
 * reactive inputs — which blocks are in view comes from an IntersectionObserver whose results live
 * in `liveShelfVisibility` (stores/live-shelf.svelte.ts), never in the DOM.
 *
 * Deliberately NOT on the shelf: docked terminals, background commands and PowerShell jobs. Each
 * already has a card in the dock rail, and none of them is in a pane's scroll — a docked terminal
 * leaves the transcript, and a backgrounded block counts as ended there.
 */
import { askText } from '$lib/utils/ask-text';
import type { Execution, TerminalOutput } from '$lib/types/terminal';
import { resolveActivityState, STALL_AFTER_MS, type ActivityState, type Quiet } from '$lib/utils/activity-state';
import { stripAnsi } from '$lib/utils/claude-pty';

/** Stubs shown before the rest collapse into "+N". */
export const SHELF_VISIBLE_MAX = 3;
/** The last-output line is cut to this many characters. */
export const SHELF_LINE_MAX = 120;

/**
 * A block the daemon has not started yet: submitted, holding its `pending-…` id until
 * `sm:exec:started` renames it (execution-actions.svelte.ts). It may be queued behind a running
 * command for as long as that runs.
 */
export function isQueuedExecution(execution: Pick<Execution, 'id'>): boolean {
  return execution.id.startsWith('pending-');
}

/**
 * A block still owed an outcome: running, not dismissed, not handed to the background list.
 * A QUEUED block is left out: nothing is running yet, it has no output to show, and its
 * `startTime` is when it was queued, so a stub would call it "working" for time it spent waiting.
 * Once it starts it is renamed, its clock restarts, and it gets a stub like any other.
 */
export function isLiveExecution(execution: Execution): boolean {
  return !execution.endTime && !execution.dismissed && !execution.backgrounded && !isQueuedExecution(execution);
}

/** The slice of a rendered execution the shelf reads (see desktop-executions.ts). */
export interface PaneExecution {
  execution: Execution;
  parked: boolean;
  pane: string;
}

/**
 * The live blocks of ONE pane that are out of view. A parked block (another process's live
 * terminal, mounted but hidden) belongs to no pane on screen and is never listed: the shelf of one
 * pane must not show another pane's work. `isHidden` answers from the observer; a block it has not
 * reported on yet counts as visible, so a new command does not flash a stub before its first frame.
 */
export function liveExecutionsOutOfView(
  rendered: readonly PaneExecution[],
  pane: string,
  isHidden: (executionId: string) => boolean
): Execution[] {
  const out: Execution[] = [];
  for (const r of rendered) {
    if (r.parked || r.pane !== pane) continue;
    if (!isLiveExecution(r.execution)) continue;
    if (isHidden(r.execution.id)) out.push(r.execution);
  }
  return out;
}

/** The slice of an agent chat slot the shelf reads. */
export interface ShelfChatCandidate {
  id: string;
  ownerProcessId: string | null;
  state: ActivityState;
  /** True when this chat is the one its overlay layer is showing right now. */
  shown: boolean;
}

/**
 * The chats a pane's shelf lists: owned by the pane's process (a chat with no recorded owner is
 * the foreground process's, which is where it was opened from), not on screen, and in a state that
 * means something is happening — working, gone quiet mid-turn, or waiting on the user. An idle or
 * disconnected chat is not "live" work and stays in the dock alone.
 */
export function liveChatsForPane<T extends ShelfChatCandidate>(
  chats: readonly T[],
  paneProcessId: string | null,
  foregroundProcessId: string | null
): T[] {
  if (!paneProcessId) return [];
  return chats.filter((c) => {
    const owner = c.ownerProcessId ?? foregroundProcessId;
    if (owner !== paneProcessId || c.shown) return false;
    return c.state === 'working' || c.state === 'stalled' || c.state === 'needs-input';
  });
}

/** One stub, already resolved by the component. */
export interface ShelfItem {
  key: string;
  state: ActivityState;
  /** Ordering timestamp: when the block started, or the chat's last activity. */
  at: number;
}

/**
 * Order: whatever is waiting on the user first (that is the one that costs something while it is
 * out of sight), then the most recent. Stable for equal keys.
 */
export function orderShelfItems<T extends ShelfItem>(items: readonly T[]): T[] {
  return items
    .map((item, index) => ({ item, index }))
    .sort((a, b) => {
      const an = a.item.state === 'needs-input' ? 0 : 1;
      const bn = b.item.state === 'needs-input' ? 0 : 1;
      if (an !== bn) return an - bn;
      if (a.item.at !== b.item.at) return b.item.at - a.item.at;
      return a.index - b.index;
    })
    .map(({ item }) => item);
}

/** The stubs to draw and how many collapse into "+N" (all of them when expanded). */
export function splitOverflow<T>(items: readonly T[], max = SHELF_VISIBLE_MAX, expanded = false): { shown: T[]; overflow: number } {
  if (expanded || items.length <= max) return { shown: [...items], overflow: 0 };
  // Never "+1": a stub takes the same room as the counter that would replace it.
  const keep = Math.max(1, max - 1);
  return { shown: items.slice(0, keep), overflow: items.length - keep };
}

/**
 * One line of output as plain text: control sequences stripped, a carriage-return redraw reduced to
 * what is left on screen (a progress bar's last frame), whitespace collapsed, cut to `max`.
 */
export function cleanLine(raw: string, max = SHELF_LINE_MAX): string {
  let text = stripAnsi(raw);
  const cr = text.lastIndexOf('\r');
  if (cr >= 0) {
    const tail = text.slice(cr + 1);
    text = tail.trim() ? tail : text.slice(0, cr);
  }
  // eslint-disable-next-line no-control-regex
  text = text.replace(/[\u0000-\u001f\u007f]/g, ' ').replace(/\s+/g, ' ').trim();
  return text.length > max ? text.slice(0, max - 1) + '…' : text;
}

/** The last non-blank line of a chunk of text, cleaned. */
export function lastLineOf(text: string | undefined, max = SHELF_LINE_MAX): string {
  if (!text) return '';
  const lines = text.split('\n');
  for (let i = lines.length - 1; i >= 0; i--) {
    const line = cleanLine(lines[i], max);
    if (line) return line;
  }
  return '';
}

/**
 * The last thing a block said, from what the transcript already holds. A PTY's output is a screen
 * the transcript does not carry, so for an inline terminal this returns '' and the component reads
 * the daemon's preview instead (`processPreview`, the same lines a dock card shows).
 */
export function lastOutputLine(outputs: readonly TerminalOutput[], max = SHELF_LINE_MAX): string {
  for (let i = outputs.length - 1; i >= 0; i--) {
    const o = outputs[i];
    let line = '';
    switch (o.type) {
      case 'text': line = lastLineOf(o.block.content, max); break;
      case 'error':
      case 'info': line = lastLineOf(o.message, max); break;
      case 'ai-response': line = lastLineOf(o.content, max); break;
      case 'object': line = cleanLine(o.data.displayName ?? '', max); break;
      case 'pty': return '';
    }
    if (line) return line;
  }
  return '';
}

/** When the block last produced output, from the transcript; undefined when it has said nothing. */
export function lastOutputAt(outputs: readonly TerminalOutput[]): number | undefined {
  for (let i = outputs.length - 1; i >= 0; i--) {
    const o = outputs[i];
    if (o.type === 'text') {
      const t = Date.parse(o.block.timestamp);
      if (!Number.isNaN(t)) return t;
    }
  }
  return undefined;
}

/** What the daemon's classifier said about a terminal (stores/process-activity.svelte.ts). */
export interface DaemonActivityHint {
  state: 'needs-input' | 'working' | 'idle' | 'unknown';
  evidence?: string;
  status?: string;
  lastOutputAt?: string;
  /** Gone quiet while working, as the daemon decided it (ActivityQuiet.cs); absent when it is not. */
  quiet?: Quiet;
}

/**
 * A running block's state in the shared vocabulary. A block is live by definition, so it is
 * connected and busy unless the daemon says its terminal is idle; it is waiting on the user only
 * when the daemon says so, and stalled only when the daemon says it has gone quiet (ActivityQuiet:
 * it read the agent's hooks and the process tree before saying so). A command's own silence is
 * never a stall here: `sleep 600`, a quiet build and a test run all print nothing for minutes, and
 * a page holds no evidence about what runs under them. (The silence `previewLastOutputAt` and the
 * transcript could measure is exactly the guess this used to make.)
 */
export function executionShelfState(
  _execution: Pick<Execution, 'startTime' | 'outputs'>,
  daemon: DaemonActivityHint | undefined,
  _previewLastOutputAt: string | undefined,
  now: number
): ActivityState {
  const quiet = daemon?.state === 'working' ? daemon.quiet : undefined;
  return resolveActivityState({
    connected: true,
    busy: daemon?.state !== 'idle',
    blockedOnUser: daemon?.state === 'needs-input',
    // Stalled is the daemon's word: its quiet carries the last sign of life; with none, the block is working now.
    lastActivityAt: quiet ? Math.min(quiet.since, now - STALL_AFTER_MS - 1) : now,
    now
  });
}

/**
 * A running block's one line. An inline terminal says what the daemon saw: the question it is
 * waiting on, else the program's own status line, else the last line of its screen preview. Any
 * other block says the last thing its transcript holds.
 */
export function executionShelfLine(
  outputs: readonly TerminalOutput[],
  daemon: DaemonActivityHint | undefined,
  previewLines: readonly string[] | undefined,
  max = SHELF_LINE_MAX
): string {
  if (!outputs.some((o) => o.type === 'pty')) return lastOutputLine(outputs, max);
  if (daemon?.state === 'needs-input' && daemon.evidence) return cleanLine(askText(daemon.evidence) ?? daemon.evidence, max);
  if (daemon?.status) return cleanLine(daemon.status, max);
  return lastLineOf(previewLines?.join('\n'), max);
}

/** The session manager an inline terminal runs under (a PTY block carries it on its pty output). */
export function sessionManagerOf(execution: Pick<Execution, 'sessionManagerId' | 'outputs'>): string | undefined {
  if (execution.sessionManagerId) return execution.sessionManagerId;
  for (const o of execution.outputs) if (o.type === 'pty' && o.sessionManagerId) return o.sessionManagerId;
  return undefined;
}

/** `7s`, `4m 05s`, `2h 03m`. */
export function formatElapsed(ms: number): string {
  const s = Math.max(0, Math.floor(ms / 1000));
  if (s < 60) return `${s}s`;
  const m = Math.floor(s / 60);
  if (m < 60) return `${m}m ${String(s % 60).padStart(2, '0')}s`;
  const h = Math.floor(m / 60);
  return `${h}h ${String(m % 60).padStart(2, '0')}m`;
}

/** The scroll metrics a follow decision reads (an HTMLElement satisfies it). */
export interface ScrollMetrics {
  scrollHeight: number;
  scrollTop: number;
  clientHeight: number;
}

/**
 * After a shelf above a scroller changed height: does the scroller follow the bottom? One that
 * followed still does (it is re-pinned, or the newest rows sit under the fold). One the user had
 * scrolled away from follows again if the resize left it at the bottom — a shrinking shelf grows the
 * scroller without a scroll event, and "back at the bottom resumes following" must still hold.
 * `follows` undefined means never scrolled, which follows.
 */
export function followsAfterResize(el: ScrollMetrics, follows: boolean | undefined, slackPx: number): boolean {
  return follows !== false || el.scrollHeight - el.scrollTop - el.clientHeight <= slackPx;
}

/**
 * Where focus goes when the focused stub has left: the stub now at its position (the next one), else
 * the last, else -1 (none left: the caller tries the toggle, then the pane).
 */
export function neighbourIndex(previousIndex: number, remaining: number): number {
  if (remaining <= 0) return -1;
  return Math.min(Math.max(0, previousIndex), remaining - 1);
}
