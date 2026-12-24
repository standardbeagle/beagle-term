/** One name for a surface, whichever host it is on. */
export function surfaceKey(sessionManagerId: string, ownerProcessId: string, id: string): string {
  return `${sessionManagerId}\u001f${ownerProcessId}\u001f${id}`;
}
