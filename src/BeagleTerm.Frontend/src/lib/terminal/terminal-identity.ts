import identity from '../../../terminal-identity.json';

/**
 * What a BeagleTerm terminal says it is, from the one file the daemon also reads
 * (`terminal-identity.json`; the daemon puts it in every PTY's environment — TERM_PROGRAM,
 * TERM_PROGRAM_VERSION, FORCE_HYPERLINK — in TerminalIdentity.cs). The frontend's part is the
 * escape-sequence half: the replies a program gets when it asks the terminal directly.
 */
export const TERMINAL_NAME: string = identity.name;
export const TERMINAL_VERSION: string = identity.version;

/**
 * The XTVERSION reply (`CSI > q` → `DCS > | text ST`). xterm.js does not answer it, so a program
 * that identifies the terminal this way (agy, neovim, yazi, notcurses-based tools) got nothing and
 * fell back to guessing from `TERM` and the DA2 reply, which name only "an xterm".
 */
export function xtversionReply(): string {
  return `\x1bP>|${TERMINAL_NAME} ${TERMINAL_VERSION}\x1b\\`;
}

/** The part of xterm's Terminal this needs. */
export interface IdentityTerminal {
  parser: {
    registerCsiHandler(
      id: { prefix?: string; final: string },
      handler: (params: (number | number[])[]) => boolean
    ): { dispose(): void };
  };
  input(data: string, wasUserInput?: boolean): void;
}

/**
 * Answers the identity queries xterm.js leaves unanswered. Only XTVERSION today: DA1/DA2 are
 * xterm's own and stay so (a program reads DA2's "xterm patch 276" as which xterm features to use,
 * which is true of the emulator). Only `Ps = 0` (or none) is XTVERSION; anything else is left to
 * xterm.
 */
export function registerTerminalIdentity(terminal: IdentityTerminal): { dispose(): void } {
  return terminal.parser.registerCsiHandler({ prefix: '>', final: 'q' }, (params) => {
    const ps = params.length === 0 ? 0 : params[0];
    if (ps !== 0) return false;
    terminal.input(xtversionReply(), false);
    return true;
  });
}
