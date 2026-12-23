/** Said of a finished download whose file was still being added to; empty when it was not. */
export function grewNote(asOf: string | null | undefined): string {
  const start = asOf ? new Date(asOf) : null;
  if (!start || Number.isNaN(start.getTime())) return '';
  return `The file grew while downloading; you have it as of ${start.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' })}.`;
}
