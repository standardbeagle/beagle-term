// e2e: windows: drives WSL
/** file-table.spec.ts on WSL. */
import { test } from '../fixtures/shared';
import { checkWslSessionServer, closeAllSessions, e2eWslDistro } from '../fixtures';
import { terminalTable } from '../fixtures/file-table';

test.describe('files into terminals', () => {
  test.afterEach(async () => { await closeAllSessions().catch(() => {}); });

  terminalTable(test, 'WSL', `wsl://${e2eWslDistro() ?? ''}`,
    async () => (!e2eWslDistro() ? 'No WSL distro' : (await checkWslSessionServer()) ? null : 'No WSL session server'));
});
