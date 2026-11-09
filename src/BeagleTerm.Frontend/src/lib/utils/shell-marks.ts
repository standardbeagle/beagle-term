/**
 * Shell integration (OSC 133) for prompt-to-prompt jumping. A shell that emits `OSC 133 ; A` at the
 * start of each prompt lets the terminal remember where prompts are; Ctrl+Shift+Up/Down then scroll
 * to the previous/next one. Pure: the caller supplies the marker lines.
 */

/** The OSC 133 sub-command letter (`A` prompt start, `D;code` command end, ...), or undefined. */
export function osc133Kind(data: string): string | undefined {
  const k = data.split(';', 1)[0];
  return /^[A-D]$/.test(k) ? k : undefined;
}

/**
 * The exit status in an `OSC 133 ; D ; <code>` payload. `D` with no code means "finished, status
 * unknown" and gives undefined, as does anything that is not a plain integer. The rule matches the
 * emulator's (any signed integer up to 32 bits wide, negative or NTSTATUS-sized included): 0 is
 * success, everything else is failure, and both sides must agree or a bar vanishes on reattach.
 */
export function osc133ExitCode(data: string): number | undefined {
  const [kind, code] = data.split(';');
  if (kind !== 'D' || code === undefined || !/^-?\d{1,10}$/.test(code)) return undefined;
  const n = Number(code);
  if (n < -2147483648 || n > 4294967295) return undefined;
  return Number(code);
}

/**
 * The line to scroll to when jumping from the viewport's top line: the nearest prompt strictly
 * above it (`up`) or strictly below it (`down`). Undefined when there is none in that direction.
 */
export function pickPromptLine(promptLines: readonly number[], viewportTop: number, dir: 'up' | 'down'): number | undefined {
  const sorted = [...promptLines].sort((a, b) => a - b);
  if (dir === 'up') {
    for (let i = sorted.length - 1; i >= 0; i--) if (sorted[i] < viewportTop) return sorted[i];
    return undefined;
  }
  return sorted.find((l) => l > viewportTop);
}
