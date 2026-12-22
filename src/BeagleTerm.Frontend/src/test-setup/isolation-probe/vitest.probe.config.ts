import { resolve } from 'path';
import base from '../../../vite.config';

// The suite's own config (same pool, environment and plugins), narrowed to the two probe files and
// to ONE worker, so they always share it: see vm-isolation.test.ts. Spread, not mergeConfig: that
// concatenates `include`, which ran the whole suite inside the probe.
export default {
  ...base,
  root: resolve(__dirname, '../../..'),
  test: {
    ...base.test,
    include: ['src/test-setup/isolation-probe/*.probe.ts'],
    maxWorkers: 1,
    setupFiles: [],
  },
};
