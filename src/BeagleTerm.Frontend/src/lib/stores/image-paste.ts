/**
 * Stores an image pasted into a terminal on that terminal's host and returns the path to paste into
 * the program (terminal-image-paste.ts says why it is a path). The host is the one the terminal's
 * session manager runs on; which transport reaches it is the backend's business.
 */
import { request } from '$lib/stores/rpc';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { fileToBase64, MAX_PASTED_IMAGE_BYTES, pathForPaste } from '$lib/utils/terminal-image-paste';

export interface ImagePasteDeps {
  save(payload: { sessionManagerId: string; data: string; mimeType: string }): Promise<{ path: string }>;
  notify(title: string, body: string): void;
}

const defaultDeps: ImagePasteDeps = {
  // A paste of a large image over a slow SSH link is slow, not dead: the deadline is on silence.
  save: (payload) => request<{ path: string }>('terminal:pasteImage', payload),
  notify: (title, body) => notificationStore.showToast(title, body, 'error')
};

/** The text to paste into the program, or null (the user has been told why). */
export async function imagePasteText(
  image: File,
  sessionManagerId: string | null | undefined,
  deps: ImagePasteDeps = defaultDeps
): Promise<string | null> {
  if (!sessionManagerId) {
    deps.notify('Could not paste the image', 'This terminal is not connected to its host yet.');
    return null;
  }
  if (image.size > MAX_PASTED_IMAGE_BYTES) {
    deps.notify('Could not paste the image', `It is larger than ${MAX_PASTED_IMAGE_BYTES / (1024 * 1024)} MB.`);
    return null;
  }
  try {
    const data = await fileToBase64(image);
    const { path } = await deps.save({ sessionManagerId, data, mimeType: image.type });
    return pathForPaste(path);
  } catch (err) {
    deps.notify('Could not paste the image', err instanceof Error ? err.message : String(err));
    return null;
  }
}
