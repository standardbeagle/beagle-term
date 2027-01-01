/**
 * Consecutive text records of one stream, merged into one record per run.
 *
 * The daemon sends a command's text a line at a time (`sm:output`, one per line), and every record became its own
 * OutputBlock — a component, a `<div><pre>`, an ANSI parse. `1..10000 | % { "line $_" }` was ten thousand of them.
 * Merged per flush, the same output is a few dozen records. Only a batch that has not been appended yet is merged
 * (bufferOutput's flush, a rebuilt transcript): a record already on screen keeps its identity, so nothing that is
 * drawn is redrawn.
 *
 * A run is bounded ({@link MAX_MERGED_CHARS}) so one record stays cheap to parse and the output cap can still drop
 * the head of a long stream a piece at a time. Lines are joined with a newline unless the earlier one already ends
 * with one (each record was its own `<pre>`, so a trailing newline showed nothing); a record carrying an SGR sequence
 * is closed with a reset first, because each record used to start with fresh colours.
 */
import type { OutputBlock, TerminalOutput } from '$lib/types';

export const MAX_MERGED_CHARS = 64 * 1024;

/**
 * A daemon's text record. Daemons before 2027-01 sent, and kept in their transcripts, a note of their own ("Commit graph
 * could not open: …") as the bare text; drawn as a block it had no content, which took the whole desktop down.
 */
export const textRecord = (block: OutputBlock | string, timestamp = ''): TerminalOutput =>
  ({ type: 'text', block: typeof block === 'string' ? { content: block, stream: 'information', timestamp } : block });

type TextOutput = TerminalOutput & { type: 'text' };

export function coalesceText(items: readonly TerminalOutput[], maxChars = MAX_MERGED_CHARS): TerminalOutput[] {
  let out: TerminalOutput[] | null = null;
  let parts: string[] = [];
  let runHead: TextOutput | null = null;
  let runChars = 0;
  let runCount = 0;

  const close = () => {
    if (runHead === null) return;
    if (runCount === 1) out!.push(runHead);
    else out!.push({ ...runHead, block: { ...runHead.block, content: parts.join('') } });
    runHead = null;
    parts = [];
    runChars = 0;
    runCount = 0;
  };

  for (let i = 0; i < items.length; i++) {
    const o = items[i];
    const mergeable = o.type === 'text' && typeof o.block?.content === 'string';
    if (!mergeable) {
      if (out) { close(); out.push(o); }
      else { runHead = null; parts = []; runChars = 0; runCount = 0; }
      continue;
    }
    const text = o as TextOutput;
    const content = text.block.content;
    if (runHead !== null && runHead.block.stream === text.block.stream && runChars + content.length < maxChars) {
      if (out === null) out = items.slice(0, i - runCount) as TerminalOutput[];
      const prev = parts[parts.length - 1];
      if (prev.includes('\x1b[')) parts.push('\x1b[0m');
      if (!prev.endsWith('\n')) parts.push('\n');
      parts.push(content);
      runChars += content.length + 1;
      runCount++;
      continue;
    }
    if (out) close();
    runHead = text;
    parts = [content];
    runChars = content.length;
    runCount = 1;
  }
  if (out === null) return items as TerminalOutput[];
  close();
  return out;
}
