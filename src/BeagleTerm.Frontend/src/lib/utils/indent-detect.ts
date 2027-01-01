/** How far into a file is read: enough to see its habit, and quick on a large one. */
const MAX_LINES = 1000;

/**
 * One step of the indentation a file already uses: a tab, or its number of spaces. Null when nothing
 * in it is indented. Counted from the lines that go deeper than the line before them, so a block
 * nested twice still reads as one step.
 */
export function detectIndent(content: string): string | null {
  const steps = new Map<string, number>();
  let depth = 0;
  for (const line of content.split('\n', MAX_LINES)) {
    if (!line.trim()) continue;
    if (line.startsWith('\t')) {
      steps.set('\t', (steps.get('\t') ?? 0) + 1);
      continue;
    }
    const spaces = line.length - line.trimStart().length;
    const step = spaces - depth;
    depth = spaces;
    if (step >= 2 && step <= 8) steps.set(' '.repeat(step), (steps.get(' '.repeat(step)) ?? 0) + 1);
  }
  let best: string | null = null;
  for (const [step, count] of steps) if (best === null || count > steps.get(best)!) best = step;
  return best;
}
