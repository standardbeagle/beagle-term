// What the models-browser tier builds before its models run (testwalk.kdl): the backend and session server the driver starts.
import { buildRoot } from './build-root.mjs';

process.env.BEAGLE_PLAYWRIGHT_BUILD_ROOT = buildRoot;
const { buildBackend } = await import('../fixtures/backend-build.mjs');
buildBackend();
