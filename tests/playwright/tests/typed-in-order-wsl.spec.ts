// e2e: windows: drives WSL
/** typed-in-order.spec.ts on WSL, where the hand-over to a new terminal takes longest. */
import { test } from '../fixtures/shared';
import { checkWslSessionServer, getDefaultWslDistro } from '../fixtures';
import { onRemoteHost } from '../fixtures/typed-in-order';

test.describe('what is typed first arrives first', () => {
  test('/tile on WSL', async ({ page }) => {
    test.setTimeout(240_000);
    const distro = await getDefaultWslDistro();
    test.skip(!distro, 'No WSL distro');
    test.skip(!(await checkWslSessionServer()), 'No WSL session server');
    await onRemoteHost(page, `wsl://${distro}`);
  });
});
