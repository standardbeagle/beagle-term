/**
 * The kinds of file a question asks for: `.pdf`, `image/*`, `application/pdf`; none named is any file. The session server checks an
 * answer by the same rule (`FileKinds.cs`): here it spares the user an upload that would be refused.
 */
export function isOfKind(kinds: readonly string[], file: { name: string; type: string }): boolean {
  if (!kinds.length) return true;
  const [name, type] = [file.name.toLowerCase(), file.type.toLowerCase().split(';')[0].trim()];
  return kinds.some((kind) => {
    if (kind.startsWith('.')) return name.endsWith(kind);
    // A type the system does not know is not refused for it.
    return !type || (kind.endsWith('/*') ? type.startsWith(kind.slice(0, -1)) : type === kind);
  });
}

const WORDS: Record<string, string> = { 'image/*': 'pictures', 'video/*': 'videos', 'audio/*': 'sound files', 'text/*': 'text files' };

/** The kinds in words: "pictures, .pdf". */
export const kindWords = (kinds: readonly string[]): string => kinds.map((k) => WORDS[k] ?? k).join(', ');
