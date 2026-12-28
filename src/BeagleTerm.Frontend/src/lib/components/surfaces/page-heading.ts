/** What a page's own first heading says, read without running or loading anything of it. Null when it begins with none. */
export function pageHeading(html: string): string | null {
  const first = new DOMParser().parseFromString(html, 'text/html').querySelector('h1, h2');
  return first?.textContent?.replace(/\s+/g, ' ').trim() || null;
}

/** Whether the page says this title itself, so that what shows the page need not say it once more above it. */
export function saysTitle(heading: string | null, title: string): boolean {
  const plain = (s: string) => s.replace(/\s+/g, ' ').trim().replace(/[.:!]+$/, '').toLowerCase();
  return heading !== null && plain(heading) === plain(title);
}
