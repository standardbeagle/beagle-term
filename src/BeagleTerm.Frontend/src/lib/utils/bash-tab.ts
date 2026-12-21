/**
 * What Tab does in the command bar in bash mode: readline's `complete`.
 *
 * - One candidate: it goes in at once (a directory ends in `/`, a file is followed by a space — the daemon writes
 *   both into the candidate, see BashModeCompletion), so `ls /us` Tab is `ls /usr/`.
 * - Several: the part they all share goes in, and the list opens, so `ls /usr/l` Tab is `ls /usr/lib` with lib/,
 *   lib32/, libexec/, local/ listed. A Tab with nothing more to share keeps the list; one with a row chosen, or on a
 *   list already open, takes that row (the first when none is chosen), as the PowerShell-mode bar does.
 *
 * PowerShell mode keeps its own Tab (show, then take); this is the bash-mode branch only.
 */

export interface TabCompletionSpan {
  replacementIndex: number;
  replacementLength: number;
  completions: { completionText: string }[];
}

export type BashTabAction =
  | { kind: 'apply'; index: number }
  | { kind: 'insert'; line: string; caret: number; replacementLength: number }
  | { kind: 'list' }
  | { kind: 'none' };

/** The longest text every one of `texts` starts with. */
export function commonPrefix(texts: readonly string[]): string {
  if (texts.length === 0) return '';
  let prefix = texts[0];
  for (const text of texts) {
    let i = 0;
    while (i < prefix.length && i < text.length && prefix[i] === text[i]) i++;
    prefix = prefix.slice(0, i);
    if (!prefix) break;
  }
  return prefix;
}

export function bashTabAction(
  input: string,
  result: TabCompletionSpan | null,
  selectedIndex: number,
  listShown: boolean,
): BashTabAction {
  if (!result || result.completions.length === 0) return { kind: 'none' };
  const { replacementIndex, replacementLength, completions } = result;
  if (replacementIndex < 0 || replacementIndex + replacementLength > input.length) return { kind: 'none' };
  if (completions.length === 1) return { kind: 'apply', index: 0 };
  if (selectedIndex >= 0) return { kind: 'apply', index: selectedIndex };

  const typed = input.slice(replacementIndex, replacementIndex + replacementLength);
  const shared = commonPrefix(completions.map((c) => c.completionText));
  if (shared.length > typed.length && shared.startsWith(typed)) {
    const before = input.slice(0, replacementIndex);
    const after = input.slice(replacementIndex + replacementLength);
    return { kind: 'insert', line: before + shared + after, caret: before.length + shared.length, replacementLength: shared.length };
  }
  return listShown ? { kind: 'apply', index: 0 } : { kind: 'list' };
}
