import { createHash } from 'node:crypto';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const repo = fileURLToPath(new URL('../../..', import.meta.url));

/**
 * Where the tier's build step puts the backend and the drivers find it. Outside the checkout, as Directory.Build.props demands of an
 * isolated build, and one per checkout: a second run builds only what changed, and two checkouts never share.
 */
export const buildRoot = join(tmpdir(), `bt-statewalk-build-${createHash('sha256').update(repo).digest('hex').slice(0, 12)}`);
