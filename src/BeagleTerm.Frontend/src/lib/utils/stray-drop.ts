/**
 * Files let go where nothing takes them: the rail, the dock, a title bar. Left alone, the web view opens the file in place of the
 * window. Whatever takes files has cancelled the event before it gets here (docs/design/file-transfer.md).
 */
export function refuseStrayDrops(target: EventTarget, refused: () => void): () => void {
  function onDrag(event: Event) {
    const data = (event as DragEvent).dataTransfer;
    if (event.defaultPrevented || !data?.types.includes('Files')) return;
    // The browser's own file field takes a drop by itself.
    if (event.target instanceof HTMLInputElement && event.target.type === 'file') return;
    event.preventDefault();
    if (event.type === 'drop') refused();
    else data.dropEffect = 'none'; // the pointer says so, and most web views then send no drop
  }
  target.addEventListener('dragover', onDrag);
  target.addEventListener('drop', onDrag);
  return () => {
    target.removeEventListener('dragover', onDrag);
    target.removeEventListener('drop', onDrag);
  };
}
