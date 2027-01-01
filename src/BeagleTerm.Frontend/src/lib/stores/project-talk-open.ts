/** Opens a talk about a project in the window, on the project's host: a terminal tile, or a `/claude` or `/acp` chat. */
import { tick } from 'svelte';
import type { TalkLaunch } from '$lib/utils/project-talk';
import { connectionKindFromString } from '$lib/utils/connection';
import { preferredManagerFor } from '$lib/utils/connection-summary';
import { hostLabelOf } from '$lib/utils/host-name';
import { desktopStore } from './desktop.svelte';
import { hostLinks } from './host-links.svelte';
import type { OverlayManager } from './overlay-manager.svelte';
import { planView } from './plan-view.svelte';

let overlays: Pick<OverlayManager, 'getOrCreateOverlay' | 'handlePtyRequest'> | null = null;

/** The window's chats, once it has them (window-start.ts). Returns the end of it. */
export function bindTalkChats(manager: NonNullable<typeof overlays>): () => void {
  overlays = manager;
  return () => { overlays = null; };
}

/** Null once it is opening, else why it cannot be. The planning page closes only when there is something to show. */
export async function openTalk(hostKey: string, launch: TalkLaunch): Promise<string | null> {
  const desktopId = desktopStore.activeDesktopId;
  if (!desktopId) return 'There is no open desktop to show it on. Open a new tab, then press again.';
  if (launch.kind === 'pty') {
    // As every tile opened for a host: through the connection the window has with it.
    const host = hostLinks.get(hostKey);
    const source = host && host.connectionKey !== 'local' && host.connectionKind && host.uri
      ? { kind: connectionKindFromString(host.connectionKind), uri: host.uri } : undefined;
    if (hostKey !== 'local' && !source) return `This window is not connected to ${hostLabelOf(hostKey)} now.`;
    planView.close();
    await tick();
    desktopStore.createPtyProcess(desktopId, launch.command!, launch.args, undefined, { name: launch.name, byUser: true, cwd: launch.cwd, ...(source ? { source } : {}) });
    return null;
  }
  // A chat belongs to a session on its host: one on this desktop first, so that it opens beside it.
  const sessionManagerId = preferredManagerFor(desktopId, hostKey) ?? hostLinks.managerOn(hostKey);
  if (!overlays || !sessionManagerId) return `There is no open tab on ${hostLabelOf(hostKey)} for a chat. Open one there, or talk in a terminal.`;
  planView.close();
  await tick();
  overlays.handlePtyRequest(overlays.getOrCreateOverlay(desktopId), {
    type: launch.kind,
    command: launch.command ?? undefined,
    args: launch.args,
    initialPrompt: launch.prompt ?? undefined,
    model: launch.model ?? undefined,
    effort: launch.effort ?? undefined,
    cwd: launch.cwd,
    sessionManagerId
  });
  return null;
}
