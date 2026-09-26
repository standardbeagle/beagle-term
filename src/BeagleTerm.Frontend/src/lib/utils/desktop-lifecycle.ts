import { getContext, setContext } from 'svelte';

const DESKTOP_LIFECYCLE_KEY = 'desktop-lifecycle';

export interface DesktopLifecycle {
  /** Whether this desktop is currently the active (visible) desktop. */
  readonly isActive: boolean;
  /** Register a callback that fires when this desktop becomes hidden. Returns an unsubscribe. */
  onHide(callback: () => void): () => void;
  /** Register a callback that fires when this desktop becomes visible. Returns an unsubscribe. */
  onShow(callback: () => void): () => void;
}

export interface DesktopLifecycleController extends DesktopLifecycle {
  /** Fire all registered hide callbacks. Called by the provider component. */
  fireHide(): void;
  /** Fire all registered show callbacks. Called by the provider component. */
  fireShow(): void;
}

/**
 * Create and provide the desktop lifecycle context for descendant components.
 * Call from the top-level component that wraps each desktop's content tree.
 *
 * The returned controller includes fireHide/fireShow methods. The provider
 * component should call these from a $effect watching the isActive prop.
 * Descendant components only see the DesktopLifecycle interface.
 *
 * Registration returns an unsubscribe, and the caller MUST invoke it on destroy:
 * a descendant that remounts (InlinePtyTerminal remounts on every foreground-
 * process switch) would otherwise leave a dead closure — and the DOM refs it
 * captures — in these arrays for the desktop's whole lifetime.
 */
export function provideDesktopLifecycle(getIsActive: () => boolean): DesktopLifecycleController {
  const hideCallbacks: Array<() => void> = [];
  const showCallbacks: Array<() => void> = [];

  const controller: DesktopLifecycleController = {
    get isActive() {
      return getIsActive();
    },
    onHide(callback: () => void) {
      hideCallbacks.push(callback);
      return () => {
        const i = hideCallbacks.indexOf(callback);
        if (i >= 0) hideCallbacks.splice(i, 1);
      };
    },
    onShow(callback: () => void) {
      showCallbacks.push(callback);
      return () => {
        const i = showCallbacks.indexOf(callback);
        if (i >= 0) showCallbacks.splice(i, 1);
      };
    },
    fireHide() {
      for (const cb of hideCallbacks) cb();
    },
    fireShow() {
      for (const cb of showCallbacks) cb();
    }
  };

  setContext(DESKTOP_LIFECYCLE_KEY, controller as DesktopLifecycle);
  return controller;
}

/**
 * Retrieve the desktop lifecycle context from a descendant component.
 * Returns undefined if no provider exists in the component tree.
 */
export function getDesktopLifecycle(): DesktopLifecycle | undefined {
  return getContext<DesktopLifecycle | undefined>(DESKTOP_LIFECYCLE_KEY);
}
