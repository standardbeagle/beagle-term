/** The two answers to a first connect to an SSH host that has no session server. The question: first-install-text.ts. */
import { connectionStore } from '$lib/stores/connection.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { TEXT } from './first-install-text';
import { openPlainSsh } from './host-install';

const notDone = (why: string) =>
  notificationStore.showToast(TEXT.notDone, why, 'error', { demand: 'Decide', groupKey: 'connection:failed' });

/** Yes: `retry` runs once the backend has it, so the next connect finds the answer. */
export async function sendHelper(connectionKey: string, label: string, retry: () => void): Promise<void> {
  if (await connectionStore.allowInstall(connectionKey)) retry();
  else notDone(TEXT.sendNotDone(label));
}

/** Plain SSH, before or while the helper is sent. */
export async function plainInstead(connectionKey: string, label: string): Promise<void> {
  const terminal = await connectionStore.plainSsh(connectionKey);
  if (terminal) openPlainSsh(label, terminal);
  else notDone(TEXT.plainNotDone);
}
