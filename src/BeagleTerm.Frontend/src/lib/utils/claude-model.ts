/** Claude's model ids, as people read them. */

/** The id without its date and its context-size mark: `claude-haiku-4-5-20251001`, `claude-opus-4-6[1m]`. */
const plain = (id: string): string => id.replace(/\[[^\]]*\]$/, '').replace(/-\d{8}$/, '');

export const sameModel = (a: string, b: string): boolean => plain(a) === plain(b);

/** `claude-sonnet-4-6` → `Sonnet 4.6`; an id of another shape stays as it is. */
export function modelName(id: string): string {
  const parts = /^claude-([a-z]+)-(\d+(?:-\d+)*)$/.exec(plain(id));
  return parts ? `${parts[1][0].toUpperCase()}${parts[1].slice(1)} ${parts[2].replace(/-/g, '.')}` : id;
}
