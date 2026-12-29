/** How a program's image starts, per protocol (sources in README.md). */
export const SIXEL = /\x1bP[\d;]*q/;
export const ITERM_IMAGE = '\x1b]1337;File=';
export const KITTY_GRAPHICS = '\x1b_G';
