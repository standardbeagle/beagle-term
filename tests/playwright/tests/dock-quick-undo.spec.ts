// e2e: linux
/**
 * Docking and bringing back in quick succession ends where the user left it, in the window and in the daemon.
 *
 * The daemon announces every write with the full rows it holds then. One about something else, made just before the
 * user's act reached it, has the old place and arrives after the act: the window took it, and a terminal brought back
 * from the dock went back onto it by itself (stores/own-edits.ts). Here another client keeps writing to the same desktop
 * while the window docks and undocks, and after each pair both must agree.
 */
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand } from '../fixtures';

const ROUNDS = 40;

for (const [title, first, last] of [['docked and brought back at once', 'dock', 'pane'], ['brought back and docked at once', 'undock', 'drawer']] as const) {
  test(`${title}, a terminal is where the user left it`, async ({ localPage: page }) => {
    test.setTimeout(180_000);
    await resetAppState(page);
    await runCommand(page, 'echo quick-undo');
    const wrong = await page.evaluate(async ({ rounds, first, last }) => {
      const load = (p: string) => import(/* @vite-ignore */ p);
      const { desktopStore } = await load('/src/lib/stores/desktop.svelte.ts');
      const { dockStore } = await load('/src/lib/stores/dock.svelte.ts');
      const { on, send } = await load('/src/lib/stores/messages.ts');
      const { tryRequest } = await load('/src/lib/stores/rpc.ts');
      const wait = (ms: number) => new Promise((r) => setTimeout(r, ms));
      const d = desktopStore.activeDesktopId as string;
      const shell = desktopStore.activeDesktop.processes[0].id as string;
      const id = desktopStore.createAndConnectProcess(d, 'local', '', 'Quick') as string;
      for (let t = 0; t < 100 && !desktopStore.activeDesktop.processes.find((p: { id: string }) => p.id === id)?.sessionManagerId; t++) await wait(100);
      const heard: string[] = [];
      let landed = '';
      const stop = on('desktop:changed', (c: any) => {
        if (c.origin?.requestId?.startsWith('other-client-')) landed = c.origin.requestId;
        const row = c.desktops?.flatMap((x: any) => x.processes ?? []).find((p: any) => p.id === id);
        if (row) heard.push(`${Math.round(performance.now())} rev ${c.rev} ${c.op} self=${c.self} origin=${c.origin?.requestId?.slice(0, 6) ?? '-'} ${row.placement?.kind ?? 'none'}`);
      });
      const out: string[] = [];
      let n = 0;
      // Somebody else's writes to the same desktop: no origin id of this window's edits on them.
      const other = () => send('desktop:updateProcess', { processId: shell, state: 'running', originRequestId: `other-client-${++n}` });
      for (let i = 0; i < rounds; i++) {
        const from = heard.length;
        if (first === 'undock') { desktopStore.dockProcess(d, id); await wait(150); }
        const [a, b] = first === 'dock'
          ? [() => desktopStore.dockProcess(d, id), () => desktopStore.foregroundProcess(d, id)]
          : [() => desktopStore.foregroundProcess(d, id), () => desktopStore.dockProcess(d, id)];
        other(); a(); other();
        await wait(i % 20);
        other(); b(); other();
        // The daemon takes these writes in order, so once the last one is announced every one before it has landed.
        // A fixed wait read a slower machine's daemon in the middle of them.
        for (let t = 0; t < 400 && landed !== `other-client-${n}`; t++) await wait(25);
        await wait(50);
        if (landed !== `other-client-${n}`) { out.push(`round ${i}: the last write was never announced; last heard ${landed}`); continue; }
        const here = dockStore.isDocked(d, id) ? 'drawer' : 'pane';
        const listed = await tryRequest('desktop:list', { host: null }, { resultTypes: ['desktop:listed'] });
        const there = listed.value?.desktops?.flatMap((x: any) => x.processes ?? []).find((p: any) => p.id === id)?.placement?.kind;
        if (here !== last || there !== last) out.push(`round ${i}: window ${here}, daemon ${there}, wanted ${last}; heard ${heard.slice(from).join(' | ')}`);
        if (dockStore.isDocked(d, id)) { desktopStore.foregroundProcess(d, id); await wait(150); }
      }
      stop();
      // The desktop is shared with the specs that follow: left there, this shell stood in front of the console, and
      // first-install looked for the console's question behind it.
      desktopStore.killProcess(d, id);
      return out;
    }, { rounds: ROUNDS, first, last });
    expect(wrong).toEqual([]);
    await resetAppState(page);
  });
}
