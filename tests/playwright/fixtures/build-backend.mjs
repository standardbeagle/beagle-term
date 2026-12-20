// The workflow's own build step (.github/workflows/e2e.yml): the run that follows sets BEAGLE_E2E_BACKEND_BUILT=true.
import { buildBackend } from './backend-build.mjs';

buildBackend();
