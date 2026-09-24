/** A draft remains dirty until a disk read or successful write establishes its baseline. */
export class EditorBuffer {
  content = $state<string | null>(null);
  savedContent = $state<string | null>(null);
  // Compute on each read; SSR-derived values cache their first result.
  get dirty() {
    return this.content !== null && this.content !== this.savedContent;
  }

  constructor(content?: string | null, dirty?: boolean) {
    if (content == null) return;
    this.content = content;
    // A clean baseline handed in at construction is a previously-loaded buffer being remounted
    // (a desktop switch away and back keeps the overlay's content in memory but destroys and
    // recreates the FileEditor component), not a fresh open — seed savedContent too so the
    // effect that reloads from disk on `savedContent === null` skips it. A genuine fresh open
    // (file tree, restore with no draft) passes content: null and still reloads.
    if (!dirty) this.savedContent = content;
  }

  read(content: string) {
    this.savedContent = content;
    this.content ??= content;
  }

  saved(content: string) {
    this.savedContent = content;
  }
}
