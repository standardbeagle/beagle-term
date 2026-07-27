import type { Terminal, ITheme } from '@xterm/xterm';
import { THEME_SLOTS, type TokenMap } from './slots';
import { THEMES, themeById, themeByAppearance, type Theme } from './registry';

/** Build an xterm ITheme from a token map. Pure — also used in tests. */
export function tokensToXterm(tokens: TokenMap): ITheme {
  return {
    background: tokens['term-bg'],
    foreground: tokens['term-fg'],
    cursor: tokens['term-cursor'],
    cursorAccent: tokens['term-cursor-accent'],
    selectionBackground: tokens['term-selection-bg'],
    selectionForeground: tokens['term-selection-fg'],
    black: tokens['ansi-black'],
    red: tokens['ansi-red'],
    green: tokens['ansi-green'],
    yellow: tokens['ansi-yellow'],
    blue: tokens['ansi-blue'],
    magenta: tokens['ansi-magenta'],
    cyan: tokens['ansi-cyan'],
    white: tokens['ansi-white'],
    brightBlack: tokens['ansi-bright-black'],
    brightRed: tokens['ansi-bright-red'],
    brightGreen: tokens['ansi-bright-green'],
    brightYellow: tokens['ansi-bright-yellow'],
    brightBlue: tokens['ansi-bright-blue'],
    brightMagenta: tokens['ansi-bright-magenta'],
    brightCyan: tokens['ansi-bright-cyan'],
    brightWhite: tokens['ansi-bright-white'],
  };
}

/**
 * Pick the appearance from the OS preference. Keys off the dark query (the
 * conventional "follow OS" approach): OS dark -> dark, otherwise -> light.
 * On real Windows/WebView2 the OS always reports a concrete light/dark setting,
 * so the only case that resolves to the light default is a browser reporting no
 * preference at all. Guarded for non-DOM (tests) -> dark.
 */
export function detectAppearance(): 'dark' | 'light' {
  if (typeof window === 'undefined' || !window.matchMedia) return 'dark';
  return window.matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light';
}

function createThemeStore() {
  let active = $state<Theme>(themeByAppearance(detectAppearance()));
  const liveTerminals = new Set<Terminal>();
  // Listeners for non-terminal JS surfaces (e.g. CodeMirror) to react to changes.
  const changeListeners = new Set<(theme: Theme) => void>();

  function applyToRoot(theme: Theme): void {
    if (typeof document === 'undefined') return;
    const root = document.documentElement;
    for (const slot of THEME_SLOTS) {
      root.style.setProperty(`--${slot}`, theme.tokens[slot]);
    }
    root.dataset.appearance = theme.appearance;
  }

  function applyToTerminals(theme: Theme): void {
    const xterm = tokensToXterm(theme.tokens);
    for (const term of liveTerminals) {
      term.options.theme = xterm;
    }
  }

  function setActive(theme: Theme): void {
    active = theme;
    applyToRoot(theme);
    applyToTerminals(theme);
    for (const fn of changeListeners) fn(theme);
  }

  return {
    get current(): Theme {
      return active;
    },
    /** Call once before mount(). Applies the OS-derived theme and starts the listener. */
    init(): void {
      setActive(themeByAppearance(detectAppearance()));
      if (typeof window !== 'undefined' && window.matchMedia) {
        const onChange = () => setActive(themeByAppearance(detectAppearance()));
        // Listen to both queries so any OS transition re-evaluates.
        window.matchMedia('(prefers-color-scheme: light)').addEventListener('change', onChange);
        window.matchMedia('(prefers-color-scheme: dark)').addEventListener('change', onChange);
      }
    },
    /** Future manual override hook (no UI in this effort). */
    setTheme(id: string): void {
      const t = themeById(id);
      if (t) setActive(t);
    },
    getXtermTheme(): ITheme {
      return tokensToXterm(active.tokens);
    },
    /** Register a live terminal so it re-themes on change. Returns an unregister fn. */
    registerTerminal(term: Terminal): () => void {
      liveTerminals.add(term);
      term.options.theme = tokensToXterm(active.tokens);
      return () => {
        liveTerminals.delete(term);
      };
    },
    /** Subscribe a JS surface (CodeMirror) to theme changes. Returns unsubscribe. */
    onChange(fn: (theme: Theme) => void): () => void {
      changeListeners.add(fn);
      return () => {
        changeListeners.delete(fn);
      };
    },
  };
}

export const themeStore = createThemeStore();
export { THEMES };
