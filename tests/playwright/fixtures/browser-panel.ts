/** A browser panel from a spec: open one, and drive it as `bctl browser <cmd>` does. */
import type { Page } from '@playwright/test';

/** Opens `url` in a panel on the desktop in front and returns the panel's id. */
export async function openPanel(page: Page, url: string): Promise<string> {
  return page.evaluate(async (address) => {
    const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: { activeDesktopId: string } };
    const bp = (await import('/src/lib/stores/browser-panels.svelte.ts' as string)) as {
      browserPanelStore: { open(desktopId: string, url: string): Promise<{ id: string }> };
    };
    return (await bp.browserPanelStore.open(ds.desktopStore.activeDesktopId, address)).id;
  }, url);
}

/** What `bctl browser <cmd>` comes to in the window. */
export async function drive(page: Page, panelId: string, cmd: string, args: Record<string, unknown> = {}): Promise<unknown> {
  return page.evaluate(async ({ id, c, a }) => {
    const bp = (await import('/src/lib/stores/browser-panels.svelte.ts' as string)) as {
      browserPanelStore: { execute(command: object): Promise<unknown> };
    };
    return bp.browserPanelStore.execute({ panelId: id, cmd: c, args: a });
  }, { id: panelId, c: cmd, a: args });
}

export const panelOf = (page: Page, panelId: string) => page.locator(`[data-testid="browser-panel"][data-panel-id="${panelId}"]`);
