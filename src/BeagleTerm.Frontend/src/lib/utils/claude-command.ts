/**
 * `/claude` as typed at the prompt: a new chat, or an earlier conversation.
 *
 *  - `/claude [--cwd <dir> | <folder>] [prompt]` starts a chat; what follows is its first prompt.
 *  - `/claude --resume [id | words]` opens the resume list, searched for the words; an id goes straight to that conversation.
 *  - `/claude --continue` goes on with the newest conversation of the folder.
 *
 * Any other option is refused: sent on as a prompt, it would be read by the agent and start a turn nobody asked for.
 * `/claude -- <prompt>` starts with a prompt that looks like an option. Pure: which conversation is meant is the host's to say.
 */
import { takeCwdOption } from './agent-cwd-option';

/** What to open of the earlier conversations: the list, searched for `query`; the one named by `pick`; or the newest. */
export interface ResumeWanted { query?: string; pick?: string; latest?: boolean }

export type ClaudeCommand =
  | { kind: 'chat'; cwd?: string; prompt?: string }
  | { kind: 'resume'; cwd?: string; what: ResumeWanted }
  | { kind: 'error'; message: string };

const CONVERSATION_ID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
/** A dash with a letter behind it. `- a list item` and `-5 degrees` are words of a prompt. */
const OPTION = /^--?[a-z][\w-]*/i;

/** The words after `/resume` or `--resume`: one conversation's id, or what to search for. */
export function resumeWanted(words: string): { pick: string } | { query: string } {
  const rest = words.trim();
  return CONVERSATION_ID.test(rest) ? { pick: rest.toLowerCase() } : { query: rest };
}

/** Reads `/claude …`, or null for any other line. */
export function parseClaudeCommand(input: string): ClaudeCommand | null {
  const typed = /^\/claude(?:\s+([\s\S]*))?$/.exec(input.trim());
  if (!typed) return null;
  const opt = takeCwdOption(typed[1] ?? '', { folderFirst: true });
  if (opt.error) return { kind: 'error', message: opt.error };
  const where = opt.cwd ? { cwd: opt.cwd } : {};

  const literal = /^--(?:\s+([\s\S]*))?$/.exec(opt.rest);
  if (literal) return { kind: 'chat', ...where, ...(literal[1] ? { prompt: literal[1] } : {}) };

  const option = OPTION.exec(opt.rest)?.[0];
  if (!option) return { kind: 'chat', ...where, ...(opt.rest ? { prompt: opt.rest } : {}) };
  const after = opt.rest.slice(option.length);
  // `--resume=<id>` is the same; anything else glued to an option is no option we know.
  const value = after.replace(/^=/, '').trim();
  const alone = after === '' || /^[\s=]/.test(after);

  if (alone && (option === '--resume' || option === '-r')) {
    if (OPTION.test(value)) return unknown(OPTION.exec(value)![0]);
    return { kind: 'resume', ...where, what: resumeWanted(value) };
  }
  if (alone && (option === '--continue' || option === '-c')) {
    if (value) return { kind: 'error', message: `${option} takes nothing after it. Send your message in the chat it opens.` };
    return { kind: 'resume', ...where, what: { latest: true } };
  }
  return unknown(option);
}

function unknown(option: string): ClaudeCommand {
  return {
    kind: 'error',
    message: `/claude does not know the option ${option}. It takes --cwd <directory> first, then --resume [id or words] or --continue. `
      + `For a message that starts with a dash: /claude -- <message>`
  };
}
