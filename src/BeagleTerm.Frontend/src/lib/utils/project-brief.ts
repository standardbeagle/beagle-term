/**
 * What an AI was told about a project ("Plan work"): the session server writes it (ProjectBrief.cs) between two markers, into the
 * program's arguments or its first prompt, and here it is found again, to be shown.
 */
const START = '[Project brief ';
const END = '[End of project brief]';

export interface ProjectBrief {
  /** When the host read it, in milliseconds. Null when the marker names no time. */
  at: number | null;
  /** What stands between the markers. */
  body: string;
}

/** The brief a text ends with, and what stands before it. Null when it ends with none. */
export function splitBrief(text: string): { before: string; brief: ProjectBrief } | null {
  const start = text.indexOf(START);
  const end = text.trimEnd().length - END.length;
  if (start < 0 || end < start || text.indexOf(END, start) !== end) return null;
  const headEnd = text.indexOf(']', start);
  const at = Date.parse(text.slice(start + START.length, headEnd));
  // On Windows a command line holds no line break, and two spaces stand for one.
  const body = text.slice(headEnd + 1, end).replace(/ {2}/g, '\n').trim();
  return { before: text.slice(0, start).trim(), brief: { at: Number.isNaN(at) ? null : at, body } };
}

/** The brief among a command's arguments. */
export function briefInArgs(args: readonly string[] | undefined): ProjectBrief | null {
  for (const a of args ?? []) {
    const found = splitBrief(a);
    if (found) return found.brief;
  }
  return null;
}
