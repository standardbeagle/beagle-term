/**
 * Making a desktop (docs/features/cli.md, Decision 7): it exists at once — the tab is up and its CLI starts on this
 * computer with its default shell — and a prompt asks only for a name. `Ctrl+T`, `Ctrl+Shift+N` and the rail's `+`
 * all come here. The prompt itself is App's (NewDesktopPrompt); this holds what it asks about.
 */
import { desktopStore } from './desktop.svelte';

function createNewDesktop() {
  let asking = $state<{ desktopId: string; defaultName: string } | null>(null);
  return {
    get asking() {
      return asking;
    },
    /** Makes the desktop and its CLI now, then asks for a name. Answers the new desktop's id. */
    create(): string {
      const id = desktopStore.createDesktop();
      desktopStore.createPowerShellProcess(id);
      asking = { desktopId: id, defaultName: desktopStore.desktops.find((d) => d.id === id)?.name ?? 'Desktop' };
      return id;
    },
    /** The prompt's answer: a name to give it, or null to keep the default. */
    finish(name: string | null): string | null {
      const asked = asking;
      asking = null;
      if (!asked) return null;
      if (name && name !== asked.defaultName) desktopStore.renameDesktop(asked.desktopId, name);
      return asked.desktopId;
    }
  };
}

export const newDesktop = createNewDesktop();
