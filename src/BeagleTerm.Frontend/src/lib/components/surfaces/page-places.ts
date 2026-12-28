/**
 * Where the reader is in each page they opened, and the text size they read pages at: kept in this browser, so a page closed,
 * opened again from the Inbox or shown after a reload is where it was left. The last pages read are kept, no more.
 */
const KEY = 'beagle.pages.v1';
export const MAX_PLACES = 60;
export const TEXT_SIZES = [0.8, 0.9, 1, 1.15, 1.3, 1.5, 1.75, 2];

type Kept = { size: number; places: Array<[string, number]> };

function read(): Kept {
  try {
    const v = JSON.parse(localStorage.getItem(KEY) ?? 'null') as Partial<Kept> | null;
    const places = Array.isArray(v?.places)
      ? v.places.filter((p): p is [string, number] => Array.isArray(p) && typeof p[0] === 'string' && typeof p[1] === 'number' && p[1] >= 0).slice(-MAX_PLACES)
      : [];
    return { size: TEXT_SIZES.includes(v?.size as number) ? (v!.size as number) : 1, places };
  } catch {
    return { size: 1, places: [] };
  }
}

let writing: ReturnType<typeof setTimeout> | null = null;
function write(k: Kept) {
  try {
    localStorage.setItem(KEY, JSON.stringify(k));
  } catch {
    // Full or refused: the page then opens at its top, which is where it would have.
  }
}

let kept: Kept | null = null;
const now = () => (kept ??= read());

export const pagePlaces = {
  get(place: string): number {
    return now().places.find(([p]) => p === place)?.[1] ?? 0;
  },
  set(place: string, top: number) {
    const k = now();
    k.places = [...k.places.filter(([p]) => p !== place), [place, top] as [string, number]].slice(-MAX_PLACES);
    // A scroll says where it is many times a second.
    writing ??= setTimeout(() => {
      writing = null;
      write(now());
    }, 300);
  },
  get textSize(): number {
    return now().size;
  },
  set textSize(size: number) {
    now().size = size;
    write(now());
  },
  /** Test seam: what a reload sees. */
  reload() {
    if (writing) {
      clearTimeout(writing);
      writing = null;
      write(now());
    }
    kept = null;
  }
};
