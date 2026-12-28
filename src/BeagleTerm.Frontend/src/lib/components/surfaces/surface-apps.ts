/**
 * Frame surfaces the window can draw itself. A frame surface carries a whole HTML page (`data.html`)
 * that any client can show in a sandbox; one that also names a known app (`data.app`) and whose data
 * that app's native renderer accepts is drawn by the renderer instead — in the app's theme, with
 * its touch handling and shared widgets — and answers through the same frame actions, so the
 * emitter cannot tell which one the user used.
 *
 * This is the ONE place that decides. It looks at the surface's data only, never at the host or the
 * transport: a WSL or SSH interview is drawn the same as a local one. Anything it does not accept
 * (an unknown app, a question kind this build does not know, a renderer that fails to load) falls
 * back to the page, which every build of bctl still sends.
 */
import { loadWithRetry } from '$lib/utils/load-retry';
import type { Component, Snippet } from 'svelte';
import type { Surface } from '$lib/stores/surfaces.svelte';
import type { ChatAttachments } from '$lib/stores/chat-attachments.svelte';
import { INTERVIEW_APP, renderableNatively } from './interview/interview-model';

/**
 * `bare`: drawn inside a container that already says the surface's title (a popup, a post card). `onacts`: the container draws the
 * renderer's buttons in its own row; it is given them, and null when they are gone. `files`: those on this round, which `act` sends
 * with the answer; null where none can be attached.
 */
export type SurfaceAppComponent = Component<{ surface: AppSurface; act: AppAct; bare?: boolean; files?: ChatAttachments | null; touch?: boolean; onacts?: (acts: Snippet | null) => void }>;

/** What a renderer reads of a surface: the window's own record has it, and so does the phone's post. */
export type AppSurface = Pick<Surface, 'id' | 'data' | 'sessionManagerId' | 'ownerProcessId'> & { state: string };

/** Sends one of the frame's actions, or with `partial` a piece of one. Resolves to a refusal in words, or null. */
export type AppAct = (surface: AppSurface, actionId: string, values?: Record<string, unknown>, opts?: { partial?: boolean }) => Promise<string | null>;

export interface SurfaceApp {
  /** True when the native renderer can draw this data in full. */
  accepts(data: Record<string, unknown>): boolean;
  load(): Promise<SurfaceAppComponent>;
}

function lazy(importer: () => Promise<{ default: SurfaceAppComponent }>): () => Promise<SurfaceAppComponent> {
  let pending: Promise<SurfaceAppComponent> | null = null;
  return () => {
    pending ??= loadWithRetry(importer).then((m) => m.default, (cause: unknown) => {
      pending = null; // A failed chunk load may succeed later (a rebuilt dev server, a flaky disk).
      throw cause;
    });
    return pending;
  };
}

export const SURFACE_APPS: Record<string, SurfaceApp> = {
  [INTERVIEW_APP]: {
    accepts: renderableNatively,
    load: lazy(() => import('./interview/InterviewSurface.svelte'))
  }
};

/** The native renderer for this surface, or null to draw it as its page. */
export function nativeAppFor(surface: { kind: string; data: Record<string, unknown> | null }): SurfaceApp | null {
  if (surface.kind !== 'frame' || !surface.data) return null;
  const id = surface.data.app;
  if (typeof id !== 'string' || !Object.prototype.hasOwnProperty.call(SURFACE_APPS, id)) return null;
  const app = SURFACE_APPS[id];
  return app.accepts(surface.data) ? app : null;
}
