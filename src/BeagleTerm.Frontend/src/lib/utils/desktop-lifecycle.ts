import { getContext, setContext } from 'svelte';

const DESKTOP_LIFECYCLE_KEY = 'desktop-lifecycle';

export interface DesktopLifecycle {
  /** Whether this desktop is currently the active (visible) desktop. */
  readonly isActive: boolean;
  /** Register a callback that fires when this desktop becomes hidden. */
  onHide(callback: () => void): void;
  /** Register a callback that fires when this desktop becomes visible. */
  onShow(callback: () => void): void;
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
    },
    onShow(callback: () => void) {
      showCallbacks.push(callback);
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
