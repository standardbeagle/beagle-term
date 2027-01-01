/**
 * A terminal that ended with the computer, not with the session server alone (`continuable[id].gone`, the daemon's
 * restart record): what it was, and the user's words for it. The daemon decides what opens again by itself; this only
 * reads the answer and says it.
 */
import { hostLabelOf } from './host-name';
import { dayTime } from './formats.svelte';

export interface GoneWork {
  /** `machine`: the computer started again, proven. `unknown`: it did, or the user signed out; which one is not known. */
  cause: 'machine' | 'unknown';
  /** When the computer started again, ms. */
  at?: number;
  /** A shell, rather than a terminal that was one command. */
  shell: boolean;
  /** The folder the shell was in, and whether it can be opened now. */
  cwd?: string;
  folder?: 'there' | 'gone' | 'unreachable' | 'unknown';
  /** What ran in it; `line` types it again. `withheld`: its arguments were not kept, as they may hold a password. */
  program?: { name: string; line?: string; withheld?: true };
}

/** What a reopened shell's block says; `line` is what its "Run again" types. */
export interface ReopenedNote { message: string; line?: string }

const FOLDERS = ['there', 'gone', 'unreachable', 'unknown'] as const;
/** A line that is typed for the user holds no key but its text: a control character in it would be one. */
// eslint-disable-next-line no-control-regex
const CONTROL = /[\u0000-\u001f\u007f-\u009f]/;

export function parseGone(value: unknown, cwd?: unknown): GoneWork | undefined {
  if (!value || typeof value !== 'object') return undefined;
  const v = value as Record<string, unknown>;
  if (typeof v.shell !== 'boolean') return undefined;
  const at = typeof v.at === 'string' ? Date.parse(v.at) : NaN;
  const folder = FOLDERS.find((f) => f === v.folder);
  const p = v.program && typeof v.program === 'object' ? (v.program as Record<string, unknown>) : null;
  const line = typeof p?.line === 'string' && p.line !== '' && !CONTROL.test(p.line) ? p.line : undefined;
  return {
    cause: v.cause === 'machine' ? 'machine' : 'unknown',
    ...(Number.isNaN(at) ? {} : { at }),
    shell: v.shell,
    ...(typeof cwd === 'string' && cwd !== '' ? { cwd } : {}),
    ...(folder ? { folder } : {}),
    ...(typeof p?.name === 'string' && p.name !== '' ? { program: { name: p.name, ...(line ? { line } : {}), ...(p.withheld === true ? { withheld: true as const } : {}) } } : {})
  };
}

/** "your computer restarted at 3:12 AM". */
function whatHappened(gone: GoneWork, hostKey: string | undefined, now: number): string {
  const computer = !hostKey ? 'the computer it ran on' : hostKey === 'local' ? 'your computer' : hostLabelOf(hostKey);
  const time = gone.at === undefined ? '' : dayTime(gone.at, now);
  const when = time ? ` at ${time}` : '';
  return gone.cause === 'machine' ? `${computer} restarted${when}` : `${computer} restarted or you signed out`;
}

function wasRunning(program: NonNullable<GoneWork['program']>): string {
  return `${program.name} was running.${program.withheld ? ' The rest of its command was not kept, because it may hold a password or a key.' : ''}`;
}

/** Why "Run again" typed nothing, from the daemon's reason. */
export function notTypedText(code: string | undefined, line: string): string {
  switch (code) {
    case 'draft-present': return 'Not typed: there is unsent text in this terminal. Send or clear it first.';
    case 'no-input-box':
    case 'question': return 'Not typed: this terminal is asking something. Answer it first.';
    case 'not-at-prompt': return `Not typed: BeagleTerm can't tell that this terminal is ready for a command. You can type it yourself: ${line}`;
    case 'process-exited': return 'Not typed: this terminal has ended.';
    default: return 'It may not have been typed. Look at the terminal before you try again.';
  }
}

/** What the pane of a terminal that is not open again says. */
export function describeGone(gone: GoneWork, hostKey: string | undefined, now = Date.now()): string {
  const said = [`This terminal ended when ${whatHappened(gone, hostKey, now)}.`];
  if (gone.shell) {
    const folder = gone.cwd ? `Its folder ${gone.cwd}` : 'Its folder';
    if (gone.folder === 'gone') said.push(`${folder} is no longer there. Choose another one to reopen it.`);
    else if (gone.folder === 'unreachable') said.push(`${folder} can't be reached yet. Connect its drive or network, then reopen it.`);
    else if (gone.folder === 'unknown') said.push('The folder it was in is not known. Choose one to reopen it.');
    if (gone.program) said.push(wasRunning(gone.program));
  }
  return said.join(' ');
}

/** What the new block of a shell that is open again says. */
export function reopenedNote(gone: GoneWork, hostKey: string | undefined, now = Date.now()): ReopenedNote {
  const p = gone.program;
  return {
    message: `Reopened after ${whatHappened(gone, hostKey, now)}.${p ? ` ${wasRunning(p)}` : ''}`,
    ...(p?.line ? { line: p.line } : {})
  };
}
