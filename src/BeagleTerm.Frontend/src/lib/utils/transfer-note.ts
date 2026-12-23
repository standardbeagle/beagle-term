/** Said of a finished download whose file was still being added to; empty when it was not. */
export function grewNote(asOf: string | null | undefined, now = new Date()): string {
  const start = asOf ? new Date(asOf) : null;
  if (!start || Number.isNaN(start.getTime())) return '';
  // A long download may have begun on another day.
  const day = start.toDateString() === now.toDateString() ? '' : `${start.toLocaleDateString()} `;
  return `The file grew while downloading; you have it as of ${day}${start.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' })}.`;
}
