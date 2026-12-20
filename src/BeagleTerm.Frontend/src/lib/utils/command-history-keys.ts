/**
 * The command bar's shell-style history keys — only the keys. Which entry a key lands on is the daemon's answer
 * (`search`, ps-bash's HistorySearch over the session's history); plain ↑/↓ is the bar's existing recall (`plainUp` /
 * `plainDown`). What this owns is the line-editor state between presses:
 *
 * - **↑ / ↓ with text typed** search for entries starting with it (readline's history-search-backward/-forward). With
 *   an empty line, or while a plain recall is on the line, they are plain recall as before. ↓ past the newest match
 *   puts the typed text back.
 * - **Ctrl+R** opens an inline reverse incremental search (bash's `(reverse-i-search)`): typing filters, Ctrl+R again
 *   goes older, Enter runs the match, Esc / Ctrl+G cancel back to what was on the line, → or Tab put the match on the
 *   line to edit; any other movement key accepts the match and then does its own thing.
 * - **Ctrl+C on a typed line** (nothing running, nothing selected) and **Esc** clear it. The cleared line is not
 *   history, but it is not lost either: the next ↑ from the empty line brings it back first, as the line in progress.
 *
 * Steps run one after another (a second ↑ waits for the first answer, so it goes on from where that one landed), and a
 * cancel or an edit drops answers still on their way.
 */
import type { HistoryMatch, HistorySearchStep } from '$lib/stores/history-search';

export interface ReverseSearchView {
  query: string;
  match: HistoryMatch | null;
  /** A query that matches nothing (bash: `(failed reverse-i-search)`). */
  failed: boolean;
}

export interface HistoryKeysDeps {
  getLine(): string;
  setLine(line: string): void;
  search(step: HistorySearchStep, signal: AbortSignal): Promise<HistoryMatch | null>;
  /** The bar's plain recall, as it was before any of this. */
  plainUp(): void;
  plainDown(): void;
  /** Plain recall starts again from the newest entry. */
  resetPlain(): void;
  /** Submit a line, exactly as Enter on the bar does. */
  run(line: string): void;
  /** The reverse search opened, changed or closed (null). */
  onSearchChange(view: ReverseSearchView | null): void;
}

export interface KeyLike {
  key: string;
  ctrlKey?: boolean;
  altKey?: boolean;
  metaKey?: boolean;
  shiftKey?: boolean;
}

export interface KeyContext {
  /** ↑ recalls only from the first line of a multi-line input, ↓ only from the last. */
  caretOnFirstLine?: boolean;
  caretOnLastLine?: boolean;
  /** The textarea has a selection: Ctrl+C copies it. */
  hasSelection?: boolean;
}

/** `handled`: the caller prevents the default and stops. `pass`: the caller handles the key as it did before. */
export type KeyOutcome = 'handled' | 'pass';

interface Search {
  query: string;
  match: HistoryMatch | null;
  failed: boolean;
  original: string;
}

export function createHistoryKeys(deps: HistoryKeysDeps) {
  let search: Search | null = null;
  let prefix: { query: string; index: number | undefined; shown: string } | null = null;
  /** What plain recall last put on the line: ↑ from it is plain recall, not a prefix search for it. */
  let plainShown: string | null = null;
  /** The line Ctrl+C / Esc cleared: the first ↑ from an empty line brings it back. */
  let inProgress: string | null = null;
  /** Bumped by anything that makes an answer on its way meaningless. */
  let generation = 0;
  let chain: Promise<void> = Promise.resolve();
  let aborter = new AbortController();

  function step(fn: (gen: number, signal: AbortSignal) => Promise<void>): Promise<void> {
    const gen = generation;
    const signal = aborter.signal;
    chain = chain.then(() => (gen === generation ? fn(gen, signal) : undefined)).catch(() => {});
    return chain;
  }

  function invalidate() {
    generation++;
    aborter.abort();
    aborter = new AbortController();
  }

  function view(): ReverseSearchView | null {
    return search ? { query: search.query, match: search.match, failed: search.failed } : null;
  }

  function emit() {
    deps.onSearchChange(view());
  }

  function closeSearch() {
    if (!search) return;
    search = null;
    invalidate();
    emit();
  }

  /** Re-asks the reverse search for the current query, from `before` (exclusive), skipping `shown`. */
  function reverseStep(before: number | undefined, shown: string | undefined): Promise<void> {
    return step(async (gen, signal) => {
      if (!search) return;
      const query = search.query;
      if (!query) {
        search.match = null;
        search.failed = false;
        emit();
        return;
      }
      const m = await deps.search({ mode: 'reverse', query, ...(before !== undefined ? { from: before } : {}), ...(shown ? { shown } : {}) }, signal);
      if (gen !== generation || !search || search.query !== query) return;
      if (m) {
        search.match = m;
        search.failed = false;
        deps.setLine(m.command);
      } else {
        // bash keeps the last match on the line and says the search failed.
        search.failed = true;
      }
      emit();
    });
  }

  function clearLine() {
    const line = deps.getLine();
    if (line) inProgress = line;
    prefix = null;
    plainShown = null;
    deps.setLine('');
    deps.resetPlain();
  }

  function handleSearchKey(e: KeyLike): KeyOutcome {
    const s = search!;
    const ctrl = !!e.ctrlKey && !e.altKey && !e.metaKey;
    if (ctrl && e.key.toLowerCase() === 'r') {
      // Older: from the match (or from the newest, before the first one), skipping the same command.
      void reverseStep(s.match?.index, s.match?.command);
      return 'handled';
    }
    if ((ctrl && e.key.toLowerCase() === 'g') || e.key === 'Escape') {
      const original = s.original;
      closeSearch();
      deps.setLine(original);
      return 'handled';
    }
    if (ctrl && e.key.toLowerCase() === 'c') {
      closeSearch();
      clearLine();
      return 'handled';
    }
    if (e.key === 'Enter' && !e.shiftKey) {
      const line = s.match?.command ?? deps.getLine();
      closeSearch();
      reset();
      deps.run(line);
      return 'handled';
    }
    if (e.key === 'ArrowRight' || e.key === 'Tab') {
      // On the line to edit; the caret goes to its end (the caller's default for a fresh value).
      closeSearch();
      return 'handled';
    }
    if (e.key === 'Backspace') {
      if (!e.ctrlKey && !e.altKey) {
        s.query = s.query.slice(0, -1);
        void reverseStep(undefined, undefined);
      }
      return 'handled';
    }
    if (e.key.length === 1 && !e.ctrlKey && !e.altKey && !e.metaKey) {
      s.query += e.key;
      // The current match may still match the longer query: search from it, inclusive.
      void reverseStep(s.match ? s.match.index + 1 : undefined, undefined);
      emit();
      return 'handled';
    }
    if (['Shift', 'Control', 'Alt', 'Meta', 'CapsLock'].includes(e.key)) return 'handled';
    // Any other key (←, Home, End, ↑, ↓, …) accepts the match and then does what it does.
    closeSearch();
    return 'pass';
  }

  function prefixStep(direction: 'backward' | 'forward'): Promise<void> {
    return step(async (gen, signal) => {
      const p = prefix;
      if (!p) return;
      const line = deps.getLine();
      if (line !== p.shown) {
        prefix = null;
        return;
      }
      const m = await deps.search({
        mode: 'prefix', query: p.query, direction, shown: line,
        ...(p.index !== undefined ? { from: p.index } : {})
      }, signal);
      if (gen !== generation || prefix !== p || deps.getLine() !== line) return;
      if (m) {
        p.index = m.index;
        p.shown = m.command;
        deps.setLine(m.command);
      } else if (direction === 'forward') {
        // Past the newest match: the typed text again.
        prefix = null;
        deps.setLine(p.query);
      }
    });
  }

  function up(ctx: KeyContext): KeyOutcome {
    if (ctx.caretOnFirstLine === false) return 'pass';
    const line = deps.getLine();
    if (prefix && line === prefix.shown) {
      void prefixStep('backward');
      return 'handled';
    }
    prefix = null;
    if (!line && inProgress !== null) {
      // The line in progress first, then the history from its newest entry.
      const text = inProgress;
      inProgress = null;
      deps.resetPlain();
      deps.setLine(text);
      plainShown = text;
      return 'handled';
    }
    if (!line || line === plainShown) {
      deps.plainUp();
      plainShown = deps.getLine();
      return 'handled';
    }
    prefix = { query: line, index: undefined, shown: line };
    void prefixStep('backward');
    return 'handled';
  }

  function down(ctx: KeyContext): KeyOutcome {
    if (ctx.caretOnLastLine === false) return 'pass';
    const line = deps.getLine();
    if (prefix && line === prefix.shown) {
      void prefixStep('forward');
      return 'handled';
    }
    prefix = null;
    deps.plainDown();
    plainShown = deps.getLine() || null;
    return 'handled';
  }

  /** Forget the line-editor state: a line was submitted. */
  function reset() {
    invalidate();
    prefix = null;
    plainShown = null;
    inProgress = null;
  }

  return {
    /** The reverse search's state, for the bar to draw; null when closed. */
    get search(): ReverseSearchView | null { return view(); },

    /**
     * Keys the bar sends here BEFORE its own handling; `pass` leaves the key to it. The bar sends ↑/↓ only when no
     * completion list is open, and Ctrl+C only when nothing was running to stop.
     */
    handleKey(e: KeyLike, ctx: KeyContext = {}): KeyOutcome {
      if (search) return handleSearchKey(e);
      const ctrl = !!e.ctrlKey && !e.altKey && !e.metaKey && !e.shiftKey;
      if (ctrl && e.key.toLowerCase() === 'r') {
        prefix = null;
        invalidate();
        search = { query: '', match: null, failed: false, original: deps.getLine() };
        emit();
        return 'handled';
      }
      if (e.altKey || e.metaKey) return 'pass';
      if (e.key === 'ArrowUp' && !e.ctrlKey && !e.shiftKey) return up(ctx);
      if (e.key === 'ArrowDown' && !e.ctrlKey && !e.shiftKey) return down(ctx);
      if (ctrl && e.key.toLowerCase() === 'c') {
        if (ctx.hasSelection || !deps.getLine()) return 'pass';
        clearLine();
        return 'handled';
      }
      if (e.key === 'Escape' && !e.ctrlKey && !e.shiftKey) {
        if (!deps.getLine()) return 'pass';
        clearLine();
        return 'handled';
      }
      return 'pass';
    },

    /** The user typed or pasted: whatever was on the line is theirs now. */
    noteInput(line: string) {
      if (prefix && line !== prefix.shown) prefix = null;
      if (plainShown !== null && line !== plainShown) plainShown = null;
    },

    /** Text pasted while the reverse search is open goes into its query. Returns whether it was taken. */
    pasteIntoSearch(text: string): boolean {
      if (!search) return false;
      search.query += text.replace(/\r?\n/g, ' ');
      void reverseStep(search.match ? search.match.index + 1 : undefined, undefined);
      emit();
      return true;
    },

    reset,

    /** Resolves when every step sent so far has settled (tests). */
    settled(): Promise<void> { return chain; },
  };
}

export type HistoryKeys = ReturnType<typeof createHistoryKeys>;
