/**
 * `@file` in a chat's message box: the half-typed name at the caret, the files of the agent's own folder on its own host that
 * it can mean, and the text with one of them in it. What the folder has, and what git ignores in it, is the host's to say.
 */
import { tryRequest, type RpcOutcome } from './rpc';

/** A name being typed after `@`: where the `@` stands, and what is behind it up to the caret. */
export interface FileMention { at: number; query: string }

/** The half-typed name the caret is behind, or null: inside a name, the rest of it would stay. An `@` inside a word (an address) is none, and one in quotes may have spaces. */
export function fileMention(text: string, caret: number): FileMention | null {
  if (!/^(?:[\s)]|$)/.test(text.slice(caret))) return null;
  const typed = /(?:^|[\s(])@(?:"([^"\n]*)|([^\s"]*))$/.exec(text.slice(0, caret));
  if (!typed) return null;
  const query = typed[1] ?? typed[2];
  return { at: caret - query.length - (typed[1] === undefined ? 1 : 2), query };
}

/** The text with the file named in place of what was typed, and where the caret goes. A name with spaces is quoted. */
export function nameFile(text: string, caret: number, mention: FileMention, file: string): { text: string; caret: number } {
  const named = `@${/\s/.test(file) ? `"${file}"` : file}`;
  const rest = text.slice(caret);
  const before = text.slice(0, mention.at) + named + (/^[\s)]/.test(rest) ? '' : ' ');
  return { text: before + rest, caret: before.length + (/^\s/.test(rest) ? 1 : 0) };
}

export function completeFiles(
  at: { sessionManagerId?: string; cwd: string }, query: string, signal: AbortSignal
): Promise<RpcOutcome<{ files: string[] | null; truncated: boolean }>> {
  return tryRequest('files:complete', { ...at, query }, { signal });
}
