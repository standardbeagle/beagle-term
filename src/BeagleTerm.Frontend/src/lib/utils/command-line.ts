/**
 * Splits a command line into words with bash's quoting rules.
 *
 * The one tokenizer every slash command that takes a command line uses (`/x`, `/tile`, `/ssh`,
 * ...), so a quoted argument means the same thing to all of them. It is also the FALLBACK for a
 * spawn whose host could not say what a line runs (`launch.ts`, `sm:exec:routed` without argv): the
 * host reads the same line with ps-bash's bash parser (`BashWordExpansion`), and the host quotes
 * an alias's expansion for bash (`BashAliasExpansion.Quote`), so this has to read quoting exactly
 * as bash does or the two disagree about the words:
 *
 *  - outside quotes a backslash escapes ANY character (`a\ b` is one word, `C:\Users` is
 *    `C:Users` — as bash, and the host, read it), and backslash-newline is a line continuation;
 *  - inside single quotes nothing is special — `'it'\''s'` is how a `'` gets in;
 *  - inside double quotes a backslash escapes only `$`, `` ` ``, `"`, `\` and newline, and is kept
 *    before anything else;
 *  - `$'...'` decodes the common ANSI-C escapes;
 *  - a quoted empty string (`''`, `""`) is an argument, an empty one.
 *
 * It does NOT expand anything — no `~`, `$VAR` or glob; only the host knows those values. An
 * unterminated quote runs to the end of the line rather than failing.
 */
export function parseCommandLine(input: string): string[] {
  const words: string[] = [];
  let current = '';
  let started = false;
  let i = 0;
  const n = input.length;

  while (i < n) {
    const c = input[i];

    if (c === ' ' || c === '\t' || c === '\n') {
      if (started) words.push(current);
      current = '';
      started = false;
      i++;
      continue;
    }

    if (c === '\\') {
      if (i + 1 >= n) {
        current += c;
        started = true;
        i++;
      } else if (input[i + 1] === '\n') {
        i += 2; // line continuation: removed, and not a word of its own
      } else {
        current += input[i + 1];
        started = true;
        i += 2;
      }
      continue;
    }

    started = true;

    if (c === "'") {
      const close = input.indexOf("'", i + 1);
      const end = close < 0 ? n : close;
      current += input.slice(i + 1, end);
      i = end + 1;
      continue;
    }

    if (c === '$' && input[i + 1] === "'") {
      i += 2;
      while (i < n && input[i] !== "'") {
        if (input[i] === '\\' && i + 1 < n) {
          current += ANSI_C_ESCAPES[input[i + 1]] ?? input[i] + input[i + 1];
          i += 2;
        } else {
          current += input[i++];
        }
      }
      i++;
      continue;
    }

    if (c === '"' || (c === '$' && input[i + 1] === '"')) {
      i += c === '$' ? 2 : 1;
      while (i < n && input[i] !== '"') {
        if (input[i] === '\\' && i + 1 < n && DQ_ESCAPABLE.has(input[i + 1])) {
          if (input[i + 1] !== '\n') current += input[i + 1];
          i += 2;
        } else {
          current += input[i++];
        }
      }
      i++;
      continue;
    }

    current += c;
    i++;
  }

  if (started) words.push(current);
  return words;
}

/**
 * A recorded terminal line without its `/x` prefix: `/x htop` → `htop`, bare `/x` → ``. Only the
 * `/x` WORD — `/xclip` is not `/x` followed by `clip`.
 */
export function stripShellPrefix(line: string): string {
  return line.replace(/^\s*\/x(\s+|$)/, '').trim();
}

/** What a backslash escapes inside double quotes; before anything else it is kept. */
const DQ_ESCAPABLE = new Set(['$', '`', '"', '\\', '\n']);

/** The `$'...'` escapes the host decodes too (`BashWordExpansion.DecodeAnsiC`). */
const ANSI_C_ESCAPES: Record<string, string> = {
  n: '\n', t: '\t', r: '\r', e: '\x1b', E: '\x1b', a: '\x07', b: '\b', '\\': '\\', "'": "'", '"': '"'
};
