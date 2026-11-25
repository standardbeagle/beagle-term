/**
 * The ghost suffix drawn after the caret in the command bar.
 *
 * The ghost is painted by a mirror of the input followed by the suffix, so it can only ever be
 * text that CONTINUES what the user typed: anything else lands at the wrong offset. The old rule —
 * "the completed line, from the caret on" — was right only when the completion kept the typed
 * token as its prefix. PowerShell often rewrites it instead (`src/Be` -> `.\src\BeagleTerm\`,
 * `my doc` -> `'My Documents'`), and then the slice at the caret's index cut the rewritten line at
 * a different place: `cd src/Be` grew a ghost `BeagleTerm\`, reading `cd src/BeBeagleTerm\`.
 *
 * So: a ghost only when the caret is at the end of the input, the replaced range ends there too,
 * and the completion begins with the typed token (case-insensitively — accepting it fixes the
 * case). A rewrite shows in the dropdown only; Tab still applies it.
 */
export function computePhantomSuffix(
  input: string,
  cursorPos: number,
  replacementIndex: number,
  replacementLength: number,
  completionText: string,
): string {
  if (cursorPos !== input.length) return '';
  if (replacementIndex < 0 || replacementLength < 0) return '';
  if (replacementIndex + replacementLength !== input.length) return '';
  const typed = input.slice(replacementIndex);
  if (completionText.length <= typed.length) return '';
  if (!completionText.toLowerCase().startsWith(typed.toLowerCase())) return '';
  return completionText.slice(typed.length);
}
