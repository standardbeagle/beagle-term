/**
 * `/claude` as typed at the prompt: a new chat, or an earlier conversation.
 *
 *  - `/claude [--cwd <dir> | <folder>] [prompt]` starts a chat; what follows is its first prompt.
 *  - `/claude --resume [id | words]` opens the resume list, searched for the words; an id goes straight to that conversation.
 *  - `/claude --continue` goes on with the newest conversation of the folder.
 *
 * Before these, how Claude starts: `--model`, `--effort`, `--permission-mode` and `--add-dir` (once per directory), as the CLI
 * calls them. A value the CLI would ignore or end on is refused here, before anything starts.
 *
 * Any other option is refused: sent on as a prompt, it would be read by the agent and start a turn nobody asked for.
 * `/claude -- <prompt>` starts with a prompt that looks like an option. Pure: which conversation is meant is the host's to say.
 */
import { readToken, takeCwdOption } from './agent-cwd-option';
import { CLAUDE_PERMISSION_MODES } from './claude-messages';

/** What to open of the earlier conversations: the list, searched for `query`; the one named by `pick`; or the newest. */
export interface ResumeWanted { query?: string; pick?: string; latest?: boolean }

/** How Claude starts. Absent: as the CLI does by itself. */
export interface ClaudeStart {
  cwd?: string;
  /** The CLI's own flags, each with its value. */
  args?: string[];
  /** `--add-dir`, as typed: the host says what each names. */
  addDirs?: string[];
}

export type ClaudeCommand =
  | ClaudeStart & { kind: 'chat'; prompt?: string }
  | ClaudeStart & { kind: 'resume'; what: ResumeWanted }
  | { kind: 'error'; message: string };

const CONVERSATION_ID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
/** A dash with a letter behind it. `- a list item` and `-5 degrees` are words of a prompt. */
const OPTION = /^--?[a-z][\w-]*/i;

const EFFORTS = ['low', 'medium', 'high', 'xhigh', 'max'];
const MODES = [...CLAUDE_PERMISSION_MODES.map((m) => m.value), 'manual'];
/** The options with a value: what each needs, and which values it takes. */
const START: Record<string, { needs: string; takes?: (value: string) => boolean }> = {
  '--model': { needs: 'the name of a model', takes: (v) => /^[\w.:/@[\]-]+$/.test(v) },
  '--effort': { needs: `one of ${EFFORTS.join(', ')}`, takes: (v) => EFFORTS.includes(v) },
  '--permission-mode': { needs: `one of ${MODES.join(', ')}`, takes: (v) => MODES.includes(v) },
  '--add-dir': { needs: 'a directory' }
};

/** Takes the folder and the start options off the front, in any order. */
function takeStart(text: string): { start: ClaudeStart; rest: string } | { error: string } {
  const start: ClaudeStart = {};
  let rest = text.trim();
  for (;;) {
    if (start.cwd === undefined) {
      const at = takeCwdOption(rest, { folderFirst: true });
      if (at.error) return { error: at.error };
      if (at.cwd !== undefined) { start.cwd = at.cwd; rest = at.rest; continue; }
    }
    const option = /^--[a-z-]+(?=[\s=]|$)/.exec(rest)?.[0];
    const known = option && Object.hasOwn(START, option) ? START[option] : null;
    if (!option || !known) return { start, rest };
    const read = readToken(rest.slice(option.length).replace(/^=|^\s+/, ''), option, known.needs);
    if ('error' in read) return read;
    if (!read.token || read.token.startsWith('-') || known.takes?.(read.token) === false) return { error: `${option} needs ${known.needs}` };
    if (option === '--add-dir') (start.addDirs ??= []).push(read.token);
    else if (start.args?.includes(option)) return { error: `${option} is there twice` };
    else (start.args ??= []).push(option, read.token);
    rest = read.rest.trim();
  }
}

/** The words after `/resume` or `--resume`: one conversation's id, or what to search for. */
export function resumeWanted(words: string): { pick: string } | { query: string } {
  const rest = words.trim();
  return CONVERSATION_ID.test(rest) ? { pick: rest.toLowerCase() } : { query: rest };
}

/** Reads `/claude …`, or null for any other line. */
export function parseClaudeCommand(input: string): ClaudeCommand | null {
  const typed = /^\/claude(?:\s+([\s\S]*))?$/.exec(input.trim());
  if (!typed) return null;
  const opt = takeStart(typed[1] ?? '');
  if ('error' in opt) return { kind: 'error', message: opt.error };
  const { start } = opt;

  const literal = /^--(?:\s+([\s\S]*))?$/.exec(opt.rest);
  if (literal) return { kind: 'chat', ...start, ...(literal[1] ? { prompt: literal[1] } : {}) };

  const option = OPTION.exec(opt.rest)?.[0];
  if (!option) return { kind: 'chat', ...start, ...(opt.rest ? { prompt: opt.rest } : {}) };
  const after = opt.rest.slice(option.length);
  // `--resume=<id>` is the same; anything else glued to an option is no option we know.
  const value = after.replace(/^=/, '').trim();
  const alone = after === '' || /^[\s=]/.test(after);

  if (alone && (option === '--resume' || option === '-r')) {
    if (OPTION.test(value)) return unknown(OPTION.exec(value)![0]);
    return { kind: 'resume', ...start, what: resumeWanted(value) };
  }
  if (alone && (option === '--continue' || option === '-c')) {
    if (value) return { kind: 'error', message: `${option} takes nothing after it. Send your message in the chat it opens.` };
    return { kind: 'resume', ...start, what: { latest: true } };
  }
  return unknown(option);
}

function unknown(option: string): ClaudeCommand {
  if (option === '--cwd' || Object.hasOwn(START, option)) return { kind: 'error', message: `${option} goes before --resume, --continue and your message, and --cwd is given once.` };
  return {
    kind: 'error',
    message: `/claude does not know the option ${option}. It takes --cwd <directory>, --model, --effort, --permission-mode and --add-dir <directory> first, `
      + `then --resume [id or words] or --continue. `
      + `For a message that starts with a dash: /claude -- <message>`
  };
}
