import { afterAll } from 'vitest';
import { settleLazyLoads } from '$lib/utils/lazy-module';

// A file must not end with a lazy import still in flight. Mounting AiChat starts the markdown
// renderer's `import('./markdown')`; AiChat.ctrlc.test.ts and AcpChat.mounted.test.ts finished
// before it landed, and the vmThreads worker that ran them then sat ~55-60s before it took its next
// file (buildhost3: `tman vitest` 75s, of which every file's own time fits in ~20s). The wait follows
// the import, not the test: either file paired with any other on one worker took 61s; a 50ms pause
// at its end took 1s.
//
// Bounded, so a test that leaves a load pending on purpose (a never-resolving mock) costs its file
// at most this, never the hook timeout.
afterAll(() => settleLazyLoads(5_000));
