/**
 * Colour-scheme reporting (the "dark and light mode detection" protocol: contour, kitty, ghostty,
 * foot, WezTerm). A program learns whether the terminal is dark or light without guessing from the
 * OSC 11 background:
 *
 *  - `CSI ? 996 n` asks once; the answer is `CSI ? 997 ; 1 n` (dark) or `CSI ? 997 ; 2 n` (light).
 *  - `CSI ? 2031 h` subscribes: from then on every theme change sends the same report unasked, so
 *    neovim, helix, bat or delta can switch palettes when the user does. `CSI ? 2031 l` (and RIS)
 *    unsubscribes.
 *  - `CSI ? 2031 $ p` (DECRQM) asks whether the subscription is on: `CSI ? 2031 ; 1|2 $ y`.
 *
 * Per terminal, because the subscription belongs to whichever program asked. The answer comes from
 * the app's theme (the one the terminal is drawn with), never from the OS preference, which a
 * pinned theme overrides. Replies go through `input(…, false)`: terminal output, not typing.
 */

export type Appearance = 'dark' | 'light';

/** 1 = dark, 2 = light, as the protocol numbers them. */
export function colorSchemeReport(appearance: Appearance): string {
  return `\x1b[?997;${appearance === 'light' ? 2 : 1}n`;
}

/** The DECRQM answer for mode 2031: 1 = set, 2 = reset. */
export function colorSchemeModeReport(subscribed: boolean): string {
  return `\x1b[?2031;${subscribed ? 1 : 2}$y`;
}

type CsiParams = (number | number[])[];

/** The part of xterm's Terminal this needs. */
export interface ColorSchemeTerminal {
  parser: {
    registerCsiHandler(
      id: { prefix?: string; intermediates?: string; final: string },
      handler: (params: CsiParams) => boolean
    ): { dispose(): void };
    registerEscHandler(
      id: { intermediates?: string; final: string },
      handler: () => boolean
    ): { dispose(): void };
  };
  input(data: string, wasUserInput?: boolean): void;
}

export interface ColorSchemeSource {
  current(): Appearance;
  /** Called on every theme change; returns an unsubscribe. */
  onChange(fn: () => void): () => void;
}

const first = (p: number | number[] | undefined): number | undefined => (Array.isArray(p) ? p[0] : p);
const has2031 = (params: CsiParams): boolean => params.some((p) => first(p) === 2031);

export interface ColorSchemeReporter {
  /** Whether the program in this terminal has subscribed (DECSET 2031). */
  readonly subscribed: boolean;
  dispose(): void;
}

export function registerColorSchemeReporting(
  terminal: ColorSchemeTerminal,
  source: ColorSchemeSource
): ColorSchemeReporter {
  let subscribed = false;
  const reply = () => terminal.input(colorSchemeReport(source.current()), false);

  const disposables = [
    terminal.parser.registerCsiHandler({ prefix: '?', final: 'n' }, (params) => {
      if (params.length !== 1 || first(params[0]) !== 996) return false; // other DSRs are xterm's
      reply();
      return true;
    }),
    // DECSET/DECRST: noted, never claimed — xterm must still apply every other mode in the list.
    terminal.parser.registerCsiHandler({ prefix: '?', final: 'h' }, (params) => {
      if (has2031(params)) subscribed = true;
      return false;
    }),
    terminal.parser.registerCsiHandler({ prefix: '?', final: 'l' }, (params) => {
      if (has2031(params)) subscribed = false;
      return false;
    }),
    terminal.parser.registerCsiHandler({ prefix: '?', intermediates: '$', final: 'p' }, (params) => {
      if (params.length !== 1 || first(params[0]) !== 2031) return false; // xterm answers its own modes
      terminal.input(colorSchemeModeReport(subscribed), false);
      return true;
    }),
    // RIS resets every mode, this one included.
    terminal.parser.registerEscHandler({ final: 'c' }, () => {
      subscribed = false;
      return false;
    })
  ];
  const unsubscribe = source.onChange(() => {
    if (subscribed) reply();
  });

  return {
    get subscribed() {
      return subscribed;
    },
    dispose() {
      unsubscribe();
      for (const d of disposables) d.dispose();
    }
  };
}
