import type { Terminal, ITheme } from '@xterm/xterm';
import { THEME_SLOTS, type TokenMap } from './slots';
import './custom-themes'; // registers imported themes before settings restore the chosen one
import { THEMES, themeById, themeByAppearance, type Theme } from './registry';
import { forEachLiveTerminal, onTerminalRegistered, registerLiveTerminal } from './live-terminals';

/**
 * How the colour scheme is chosen. `system` follows the OS and keeps following it; picking a
 * theme explicitly pins it, because a user who chose "Light" at midnight did not mean "until the
 * OS changes its mind".
 */
export type AppearanceMode = 'system' | string;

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
  /** 'system', or the id of an explicitly chosen theme. */
  let mode = $state<AppearanceMode>('system');
  // Listeners for non-terminal JS surfaces (e.g. CodeMirror) to react to changes.
  const changeListeners = new Set<(theme: Theme) => void>();

  function applyToRoot(theme: Theme): void {
    if (typeof document === 'undefined') return;
    const root = document.documentElement;
    for (const slot of THEME_SLOTS) {
      root.style.setProperty(`--${slot}`, theme.tokens[slot]);
    }
    root.dataset.appearance = theme.appearance;
    // What the browser draws itself (a page in a frame, a scrollbar, a form control) follows the theme too, not the system.
    root.style.colorScheme = theme.appearance;
  }

  function applyToTerminals(theme: Theme): void {
    const xterm = tokensToXterm(theme.tokens);
    forEachLiveTerminal((term) => { term.options.theme = xterm; });
  }

  // Terminals created later are themed on registration by the shared registry.
  onTerminalRegistered((term) => { term.options.theme = tokensToXterm(active.tokens); });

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
    /** 'system', or the id of an explicitly chosen theme. */
    get mode(): AppearanceMode {
      return mode;
    },
    /** Call once before mount(). Applies the OS-derived theme and starts the listener. */
    init(): void {
      setActive(themeByAppearance(detectAppearance()));
      if (typeof window !== 'undefined' && window.matchMedia) {
        // Only follows the OS while nothing has been pinned — see AppearanceMode.
        const onChange = () => { if (mode === 'system') setActive(themeByAppearance(detectAppearance())); };
        // Listen to both queries so any OS transition re-evaluates.
        window.matchMedia('(prefers-color-scheme: light)').addEventListener('change', onChange);
        window.matchMedia('(prefers-color-scheme: dark)').addEventListener('change', onChange);
      }
    },
    /**
     * Choose the colour scheme. 'system' resumes following the OS (and re-resolves immediately,
     * so switching back to it is visible rather than waiting for the next OS change); any other
     * value pins that theme. An unknown id is ignored rather than resetting the user's choice —
     * it means a stored preference from a build that had a theme this one does not.
     */
    setMode(next: AppearanceMode): void {
      if (next === 'system') {
        mode = 'system';
        setActive(themeByAppearance(detectAppearance()));
        return;
      }
      const t = themeById(next);
      if (!t) return;
      mode = next;
      setActive(t);
    },
    getXtermTheme(): ITheme {
      return tokensToXterm(active.tokens);
    },
    /**
     * Register a live terminal so it re-themes on change. Returns an unregister fn.
     * Delegates to the shared registry so colours and fonts always reach the same terminals.
     */
    registerTerminal(term: Terminal): () => void {
      return registerLiveTerminal(term);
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
