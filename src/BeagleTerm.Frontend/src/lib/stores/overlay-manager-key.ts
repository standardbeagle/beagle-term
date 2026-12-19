/**
 * The context key the overlay manager is provided under (`overlay-manager.svelte.ts`). Its own module
 * so a component that only looks the manager up — a surface card opening a file — need not import the
 * manager, which pulls in the desktop store.
 */
export const OVERLAY_MANAGER_KEY = 'overlay-manager';
