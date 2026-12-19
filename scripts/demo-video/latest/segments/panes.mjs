// A pane's title names its project (#168): two agents on two repositories no longer read the same.
// Panes come from the built-in tmux, which opens each one as a tile.
import {installCursor, openApp, runCommand, newDesktop, spotlight, say} from '../../lib/beagle.mjs';
import {stackSh} from '../../lib/stack.mjs';

const SEED = `
set -e
mkdir -p ~/web-app/src && cd ~/web-app
[ -d .git ] || { git init -q; printf '# web-app\\n' > README.md; printf 'export const App = () => null;\\n' > src/app.tsx;
  git add . && git -c user.name=demo -c user.email=demo@example.invalid commit -qm 'web-app: first commit'; }
`;

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await stackSh(SEED).catch((e) => console.log('  seed:', e.message));
  await openApp(page, d.env.UPSTREAM_URL);
  await newDesktop(page);
  await runCommand(page, 'cd ~/web-app', {delay: 0, jitter: 0});
  // Two agents as panes beside the shell, each started in its own repository: what tmux
  // split-window does (desktopStore.createPtyProcess with `beside` + `split`), without a shell line on camera.
  await page.evaluate(async () => {
    const {desktopStore} = await import('/src/lib/stores/desktop.svelte.ts');
    const desk = desktopStore.activeDesktopId;
    const shell = desktopStore.activeDesktop.foregroundProcessId;
    const a = desktopStore.createPtyProcess(desk, 'claude', ['--role', 'review', 'Review the login form'], undefined,
      {cwd: '/home/demo/web-app', beside: shell, split: {dir: 'h', share: 0.55}});
    await new Promise((r) => setTimeout(r, 2500));
    desktopStore.createPtyProcess(desk, 'claude', ['--role', 'tests', 'Add tests for the retry path'], undefined,
      {cwd: '/home/demo/beagle-demo', beside: a, split: {dir: 'v'}});
  });
  await page.waitForFunction(() => document.querySelectorAll('.desktop-content:not(.hidden) .xterm').length >= 2, null, {timeout: 30_000})
    .catch(() => console.log('  panes: fewer than 2 terminals'));
  await page.waitForTimeout(5000);
  d.mark('go');
  await say(d, 'n12', {wait: false});
  const chips = page.locator('.desktop-content:not(.hidden) [data-testid="pane-project"]');
  const n = await chips.count();
  console.log(`  panes: ${n} project chips`);
  for (let i = 0; i < n; i++) { await spotlight(page, chips.nth(i), {ms: 1800}); await d.sleep(1300); }
  await d.sleep(2500);
};
