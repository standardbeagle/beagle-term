/**
 * Display rules for the command bar's help popup. Pure, so the choices — which parameter is
 * "current", which sets to show, what to highlight — are tested without mounting anything. The
 * daemon has already decided what the caret is on (`activeParameter` / `positionalIndex`); these
 * only pick what to draw for it.
 */
import type { CommandHelpAtCursor, CommandHelpInfo, ParameterHelp, ParameterSetHelp } from '$lib/types/command-help';

/** How many parameter sets the popup lists; the rest are summarised as "+N more". */
export const MAX_SHOWN_SETS = 3;

function sameName(a: string, b: string): boolean {
  return a.localeCompare(b, undefined, { sensitivity: 'accent' }) === 0;
}

/** The default set, else the first. */
export function defaultSet(help: CommandHelpInfo): ParameterSetHelp | undefined {
  return help.parameterSets.find((s) => s.isDefault) ?? help.parameterSets[0];
}

/**
 * The sets worth showing, best first: those that have the current parameter (a parameter picks
 * its set), then the default one, then the rest in the command's own order.
 */
export function orderedSets(help: CommandHelpInfo, activeParameter: string | null): ParameterSetHelp[] {
  const rank = (s: ParameterSetHelp) =>
    (activeParameter && s.parameters.some((p) => sameName(p.name, activeParameter)) ? 0 : 2) + (s.isDefault ? 0 : 1);
  return help.parameterSets
    .map((s, i) => ({ s, i }))
    .sort((a, b) => rank(a.s) - rank(b.s) || a.i - b.i)
    .map(({ s }) => s);
}

/**
 * The parameter the caret is on: the named one, or the positional one the bare word binds to.
 * Positions need not be contiguous (`0, 2`), so the Nth positional is the Nth by position, not
 * the one whose position equals N.
 */
export function currentParameter(at: CommandHelpAtCursor): ParameterHelp | null {
  const help = at.command;
  if (!help) return null;
  if (at.activeParameter) {
    const active = at.activeParameter;
    for (const set of orderedSets(help, active)) {
      const found = set.parameters.find((p) => sameName(p.name, active));
      if (found) return found;
    }
    return null;
  }
  if (at.positionalIndex == null) return null;
  const set = defaultSet(help);
  if (!set) return null;
  const positional = set.parameters
    .filter((p) => p.position != null)
    .sort((a, b) => (a.position ?? 0) - (b.position ?? 0));
  return positional[at.positionalIndex] ?? null;
}

/** `-Name <string>`, `-Recurse` for a switch. */
export function parameterSignature(p: ParameterHelp): string {
  return p.isSwitch ? `-${p.name}` : `-${p.name} <${p.type}>`;
}

export interface SyntaxSegment {
  text: string;
  active: boolean;
}

/**
 * The syntax line split so the current parameter's own bracketed group can be highlighted:
 * `[-Path] <string[]>` for a positional, `[-Filter <string>]` for a named one. Falls back to the
 * bare `-Name` token when the group cannot be found.
 */
export function syntaxSegments(syntax: string, parameterName: string | null): SyntaxSegment[] {
  if (!parameterName) return [{ text: syntax, active: false }];
  const escaped = parameterName.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const token = new RegExp(`-${escaped}(?![\\w-])`, 'i');
  const match = token.exec(syntax);
  if (!match) return [{ text: syntax, active: false }];

  let start = match.index;
  let end = match.index + match[0].length;
  // Widen to the enclosing group: `[[-Path] <string[]>]`, `[-Force]`, `-Name <string>`.
  let open = start;
  while (open > 0 && syntax[open - 1] === '[') open--;
  const depth = start - open;
  if (depth > 0) {
    let d = depth;
    let i = end;
    for (; i < syntax.length && d > 0; i++) {
      if (syntax[i] === '[') d++;
      else if (syntax[i] === ']') d--;
    }
    if (d === 0) { start = open; end = i; }
  } else {
    // Mandatory named parameter: `-Name <string>` — take its value placeholder too.
    const value = /^\s+<[^>]*>/.exec(syntax.slice(end));
    if (value) end += value[0].length;
  }

  const segments: SyntaxSegment[] = [];
  if (start > 0) segments.push({ text: syntax.slice(0, start), active: false });
  segments.push({ text: syntax.slice(start, end), active: true });
  if (end < syntax.length) segments.push({ text: syntax.slice(end), active: false });
  return segments;
}

/**
 * What the popup is for. `command` while the name is being typed: which command this is. `parameter` once the
 * command is entered: the argument being typed, and only when there is a parameter to describe. A daemon that does
 * not say where the caret is gets the old popup, which was always the command's.
 */
export type HelpMode = 'command' | 'parameter';

export function helpMode(help: CommandHelpAtCursor | null): HelpMode | null {
  if (!help?.command) return null;
  if (help.onCommandName ?? true) return 'command';
  return currentParameter(help) ? 'parameter' : null;
}

/** What the completion engine is showing for the word under the caret. */
export interface CompletionView {
  /** A list of choices is on screen (it shares the space above the bar with the popup). */
  listOpen: boolean;
  /** The engine has answered for the current input; until then its answer may be a list. */
  answered: boolean;
  /** The kinds of what it offered (`providerContainer`, `parameterName`, …). */
  offered: readonly string[];
}

/**
 * Whether the popup shows. The command's identity yields only to an open list. Parameter help yields to any
 * lookup of the VALUE being typed — `cd wo` is looking for a directory, and the directories are the answer, not
 * the description of -Path — and waits for the engine, so it never flashes up over a list about to open. Only
 * a parameter NAME being completed leaves it up: that is the parameter it describes.
 */
export function helpShows(help: CommandHelpAtCursor | null, view: CompletionView): boolean {
  const mode = helpMode(help);
  if (mode === 'command') return !view.listOpen;
  if (mode === 'parameter') {
    return !view.listOpen && view.answered && view.offered.every((kind) => kind === 'parameterName');
  }
  return false;
}

/**
 * What an Escape on the popup still hides after an edit. The dismissal is for the line being
 * typed: an emptied line (submitted, cleared, Ctrl+C) ends it, so the next time the command is
 * typed it is described again. Kept, it hid the popup for that command for the rest of the
 * session, until a reply named a different one.
 */
export function dismissalAfterEdit(dismissedFor: string | null, line: string): string | null {
  return line.trim() ? dismissedFor : null;
}

/** Same answer, same popup: lets a reply that changes nothing skip the repaint. */
export function sameHelp(a: CommandHelpAtCursor | null, b: CommandHelpAtCursor | null): boolean {
  if (a === b) return true;
  if (!a || !b) return false;
  return a.activeParameter === b.activeParameter
    && !!a.onCommandName === !!b.onCommandName
    && a.positionalIndex === b.positionalIndex
    && a.command?.name === b.command?.name
    && a.command?.aliasOf === b.command?.aliasOf
    && JSON.stringify(a.command?.parameterSets) === JSON.stringify(b.command?.parameterSets);
}

/** PowerShell's internal name for a module made from a script block: it names nothing a user can recognise. */
const DYNAMIC_MODULE = /^__DynamicModule_/i;

/**
 * Where the command comes from, as the card shows it: the daemon's `source` (`profile`, a module, a file path), else
 * a module name that is not PowerShell's internal `__DynamicModule_<guid>` (a daemon older than `source` still sends
 * that as `module`).
 */
export function commandSource(help: CommandHelpInfo): { label: string; path: string | null } | null {
  if (help.source) return { label: help.source, path: help.sourcePath ?? null };
  if (help.module && !DYNAMIC_MODULE.test(help.module)) return { label: help.module, path: null };
  return null;
}

/** How many parameters the card lists for a set; the rest are summarised. */
export const MAX_LISTED_PARAMETERS = 12;

/** True when no set declares a parameter. */
export function declaresNoParameters(help: CommandHelpInfo): boolean {
  return help.parameterSets.every((s) => s.parameters.length === 0);
}

/**
 * What the card says about a command whose parameters do not describe how it is called — instead of showing a bare
 * name as if it were a signature. Null when the parameter list says it all.
 */
export function argumentNote(help: CommandHelpInfo): string | null {
  switch (help.arguments) {
    case 'free':
      return `Takes free arguments: whatever follows ${help.name} is passed to it as $args. It declares no named parameters.`;
    case 'none':
      return `Takes no parameters.`;
    case 'native':
      return `Native program: its options are its own, so PowerShell cannot list them. Try ${help.name} --help.`;
    default:
      return declaresNoParameters(help) && help.commandType !== 'Application' ? 'Takes no parameters.' : null;
  }
}

/** A syntax line worth showing: not one that only repeats the name (a set with nothing in it). */
export function syntaxWorthShowing(help: CommandHelpInfo, set: ParameterSetHelp): boolean {
  const syntax = set.syntax.trim();
  return syntax.length > 0 && !sameName(syntax, help.name);
}

/** What the form button offers, and why when it cannot do more than run the bare name. */
export function formButtonTitle(help: CommandHelpInfo, shortcut: string): string {
  if (help.arguments === 'native' || help.arguments === 'free')
    return `Open ${help.name} as a form: a field for its arguments, then Run or Insert (${shortcut})`;
  if (help.arguments === 'none' || declaresNoParameters(help))
    return `Open ${help.name} as a form. It takes no parameters, so the form only runs it (${shortcut})`;
  return `Fill in ${help.name}'s parameters as a form (${shortcut})`;
}
