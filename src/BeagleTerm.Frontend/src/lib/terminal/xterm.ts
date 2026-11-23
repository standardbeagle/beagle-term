// Heavy (the xterm emulator, its addons and its stylesheet): never import this statically from
// startup code. Terminals reach it through `xterm-loader.ts`, which loads it when the first one
// is created. `import type` from `@xterm/*` is free and fine anywhere.
//
// No unit test may import this module either — see AGENTS.md (it deadlocked `tman vitest`).
// Mounted tests mock it (`InlinePtyTerminal.lazy.test.ts`).
import '@xterm/xterm/css/xterm.css';

export { Terminal } from '@xterm/xterm';
export { WebLinksAddon } from '@xterm/addon-web-links';
export { Unicode11Addon } from '@xterm/addon-unicode11';
export { UnicodeGraphemesAddon } from '@xterm/addon-unicode-graphemes';
export { SerializeAddon } from '@xterm/addon-serialize';
export { WebglAddon } from '@xterm/addon-webgl';
export { ImageAddon } from '@xterm/addon-image';
