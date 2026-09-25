/**
 * Parse a command line string into an array of arguments,
 * handling quoted strings and backslash escapes properly.
 *
 * The one tokenizer every slash command that takes a command line uses (`/x`, `/tile`, `/ssh`,
 * ...), so a quoted argument means the same thing to all of them.
 */
export function parseCommandLine(input: string): string[] {
  const result: string[] = [];
  let current = '';
  let inQuote = false;
  let quoteChar = '';
  let i = 0;

  while (i < input.length) {
    const char = input[i];

    if (inQuote) {
      if (char === '\\' && i + 1 < input.length) {
        const next = input[i + 1];
        if (next === quoteChar || next === '\\') {
          current += next;
          i += 2;
          continue;
        }
      }
      if (char === quoteChar) {
        inQuote = false;
        quoteChar = '';
      } else {
        current += char;
      }
    } else if (char === '\\' && i + 1 < input.length) {
      // Only escape quotes, backslash, space, and tab outside of quotes.
      // This preserves Windows path backslashes (C:\Users\...).
      const next = input[i + 1];
      if (next === '"' || next === "'" || next === '\\' || next === ' ' || next === '\t') {
        current += next;
        i += 2;
        continue;
      }
      current += char;
    } else if (char === '"' || char === "'") {
      inQuote = true;
      quoteChar = char;
    } else if (char === ' ' || char === '\t') {
      if (current) {
        result.push(current);
        current = '';
      }
    } else {
      current += char;
    }
    i++;
  }

  if (current) {
    result.push(current);
  }

  return result;
}
