/** The two answers to a first connect to an SSH host that has no session server. The question: first-install-text.ts. */
import { connectionStore } from '$lib/stores/connection.svelte';
import { openPlainSsh } from './host-install';

/** Yes: `retry` runs once the backend has it, so the next connect finds the answer. */
export async function sendHelper(connectionKey: string, retry: () => void): Promise<void> {
  if (await connectionStore.allowInstall(connectionKey)) retry();
}

/** Plain SSH, before or while the helper is sent. */
export async function plainInstead(connectionKey: string, label: string): Promise<void> {
  const terminal = await connectionStore.plainSsh(connectionKey);
  if (terminal) openPlainSsh(label, terminal);
}
