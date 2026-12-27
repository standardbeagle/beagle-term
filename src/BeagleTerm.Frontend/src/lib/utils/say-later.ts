/**
 * A refusal that came back after what it was about left the screen (the panel moved on to another question): said as a
 * notification that names it, so it is neither lost nor read as being about what is on screen now. The name is the
 * caller's to take at the press: a component that is gone reads its props from whatever took its place.
 */
export async function sayLater(name: string, refused: string): Promise<void> {
  const { notificationStore } = await import('$lib/stores/notifications.svelte');
  notificationStore.showToast(`About: ${name}`, refused, 'warning');
}
