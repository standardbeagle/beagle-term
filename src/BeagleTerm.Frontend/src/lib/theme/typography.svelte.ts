/**
 * Live typography: holds the current setting, pushes it to CSS tokens and to every terminal.
 *
 * The mirror of `themeStore` — same shape, same registry, same responsibility split. Persistence
 * is NOT here: `settingsStore` owns every stored preference (one channel, one place that knows
 * about `ui:pref:*`), and hands values down. This store only applies them, which is why it can
 * be driven straight from a settings screen for live preview without writing anything.
 */
import type { Terminal } from '@xterm/xterm';
import {
  DEFAULT_TYPOGRAPHY, applyTypographyToRoot, clampFontSize, clampLineHeight, type Typography
} from './typography';
import { forEachLiveTerminal, onTerminalRegistered } from './live-terminals';

function createTypographyStore() {
  let current = $state<Typography>({ ...DEFAULT_TYPOGRAPHY });

  function applyToTerminal(term: Terminal): void {
    term.options.fontFamily = current.monoFamily;
    term.options.fontSize = current.terminalSize;
    term.options.lineHeight = current.terminalLineHeight;
  }

  // Terminals created later pick the current setting up on registration, so a terminal opened
  // after a font change is never the odd one out.
  onTerminalRegistered(applyToTerminal);

  function apply(next: Typography): void {
    current = {
      ...next,
      uiSize: clampFontSize(next.uiSize),
      terminalSize: clampFontSize(next.terminalSize),
      terminalLineHeight: clampLineHeight(next.terminalLineHeight)
    };
    applyTypographyToRoot(current);
    // Changing font metrics changes how many columns fit, and no box, so no resize observer reports
    // it: a terminal on screen reads `current` and fits itself again (InlinePtyTerminal.svelte).
    forEachLiveTerminal(applyToTerminal);
  }

  return {
    get current(): Typography {
      return current;
    },
    /** Apply a complete setting. Partial updates go through `update`. */
    apply,
    /** Apply a change to one or more fields, leaving the rest alone. */
    update(patch: Partial<Typography>): void {
      apply({ ...current, ...patch });
    },
    reset(): void {
      apply({ ...DEFAULT_TYPOGRAPHY });
    }
  };
}

export const typographyStore = createTypographyStore();
