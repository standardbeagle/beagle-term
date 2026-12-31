// What the models-browser tier builds before its models run (testwalk.kdl): the backend and session server the driver starts.
//   node build.mjs <the run's folder>, the same one the driver gets. It must be outside the checkout (Directory.Build.props).
import { join, resolve } from 'node:path';

const [work] = process.argv.slice(2);
if (!work) throw new Error('usage: node build.mjs <folder outside the checkout>');
process.env.BEAGLE_PLAYWRIGHT_BUILD_ROOT = join(resolve(work), 'build');
const { buildBackend } = await import('../fixtures/backend-build.mjs');
buildBackend();
