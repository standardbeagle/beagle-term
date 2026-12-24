import { count } from '$lib/utils/formats.svelte';

/** A byte count for display: `512 B`, `1.5 KB`, `3.2 MB`, `1.25 GB`. */
export function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${count(bytes / 1024, 1)} KB`;
  if (bytes < 1024 * 1024 * 1024) return `${count(bytes / (1024 * 1024), 1)} MB`;
  return `${count(bytes / (1024 * 1024 * 1024), 2)} GB`;
}
