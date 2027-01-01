/** The entry itself: the textarea, the mirror behind it and the bar around both. */

export function createEntry() {
  let inputElement: HTMLTextAreaElement | undefined;
  let overlayElement = $state<HTMLDivElement | undefined>(undefined);
  let rootElement = $state<HTMLDivElement | undefined>(undefined);
  let inputFocused = $state(false);

  // Past ten rows the textarea scrolls; the mirror behind it does not, so it has to be
  // scrolled by hand or the phantom suffix stops tracking the caret on long input.
  function syncOverlayScroll() {
    if (overlayElement && inputElement) {
      overlayElement.scrollTop = inputElement.scrollTop;
      overlayElement.scrollLeft = inputElement.scrollLeft;
    }
  }

  return {
    get inputElement() { return inputElement; },
    set inputElement(value: HTMLTextAreaElement | undefined) { inputElement = value; },
    get overlayElement() { return overlayElement; },
    set overlayElement(value: HTMLDivElement | undefined) { overlayElement = value; },
    get rootElement() { return rootElement; },
    set rootElement(value: HTMLDivElement | undefined) { rootElement = value; },
    get inputFocused() { return inputFocused; },
    set inputFocused(value: boolean) { inputFocused = value; },
    syncOverlayScroll
  };
}

export type Entry = ReturnType<typeof createEntry>;
