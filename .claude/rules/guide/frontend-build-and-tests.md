---
paths:
  - "src/BeagleTerm.Frontend/vite.config.ts"
  - "src/BeagleTerm.Frontend/src/**/*.test.ts"
  - "src/BeagleTerm.Frontend/src/lib/components/lazy-components.ts"
  - "src/BeagleTerm.Frontend/src/lib/utils/markdown-renderer.svelte.ts"
  - "src/BeagleTerm.Frontend/src/lib/utils/pty-setup.ts"
  - "src/BeagleTerm.Frontend/src/lib/utils/pty-shrink.ts"
---

# Frontend build and unit tests

- Frontend bundle >500KB Vite warning is pre-existing, from two chunks: `main` (~1.0 MB — app
  code plus xterm, kept eager because PTY blocks restore at startup) and the lazy `FileEditor`
  chunk (~0.8 MB of CodeMirror). CodeMirror, marked + KaTeX + DOMPurify, and `yaml` load through
  `import()` only (`lazy-components.ts`, `markdown-renderer.svelte.ts`); main was 2.3 MB when
  they were static. `startup-bundle.test.ts` fails on a static import that would pull one back.

- **No unit test may import `@xterm/xterm`.** It was true of exactly one test
  (`pty-setup.test.ts`, for a pure geometry function), and that one file deadlocked
  `tman vitest` — two workers at zero CPU, no output, killed at the 10m cap — while passing
  in isolation. Vitest had to optimize the emulator plus four addons for a single late file.
  The math now lives in `pty-shrink.ts` with `pty-setup.ts` re-exporting it; collect for that
  file went 8.97s → 0.32s and the suite 10m+ → 45s. If a pure helper needs testing, split it
  out rather than importing the module that drags in the terminal.

- **Vitest runs on `vmThreads`, four workers** (`vite.config.ts`): a VM context per file keeps
  store singletons per-file (`isolate: false` breaks ~20 files) while reusing the worker and its
  environment, ~26s → ~17s. It peaks near 2GB instead of 1.1GB; that is the trade. The reused
  worker also means **a timer a file leaves pending fires during the NEXT file**: a `request()`
  deadline from a file whose `messages` mock lacked `discardQueued` threw seven unhandled errors
  attributed to `file-editor.test.ts`, every test green and the run exit 1. Read "This error
  originated in X" as "X was running", not "X is at fault"; a `messages` mock must carry every
  export `rpc.ts` calls (`send`, `on`, `onConnectionChange`, `discardQueued`) if the code under
  test can reach `rpc.ts`.
