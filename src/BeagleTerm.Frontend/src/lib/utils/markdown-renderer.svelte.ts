import { lazyModule, describeLoadError } from './lazy-module';

/**
 * The agent chats' markdown renderer, loaded on first use.
 *
 * `markdown.ts` pulls in marked, KaTeX (with its stylesheet) and DOMPurify — roughly a third of
 * a megabyte that every launch used to parse before the first prompt, although nothing renders
 * markdown until an agent chat is open. A chat calls `ensure()` when it is created and renders
 * assistant text as plain text until `render` is set; because `render` is reactive, every
 * message on screen — finished or still streaming — re-renders as markdown the moment it lands.
 *
 * A failed load is surfaced in `error` (and logged), never swallowed; the text stays readable as
 * plain text, and the next `ensure()` — the next chat to open — tries again.
 */
type Render = (content: string) => string;

let render = $state.raw<Render | null>(null);
let renderSurface = $state.raw<Render | null>(null);
let error = $state<string | null>(null);

const load = lazyModule(() => import('./markdown'));

export const markdownRenderer = {
  /** Renders sanitized HTML once loaded; null until then, and after a failed load. */
  get render(): Render | null {
    return render;
  },
  /** The surfaces' stricter renderer (`renderSurfaceMarkdown`); null until loaded. */
  get renderSurface(): Render | null {
    return renderSurface;
  },
  /** Why the renderer could not be loaded, while that is the case. */
  get error(): string | null {
    return error;
  },
  /** Starts the load if it has not started. Never rejects: a failure lands in `error`. */
  ensure(): Promise<void> {
    if (render) return Promise.resolve();
    return load().then(
      (module) => {
        render = module.renderMarkdown;
        renderSurface = module.renderSurfaceMarkdown;
        error = null;
      },
      (cause: unknown) => {
        error = describeLoadError(cause);
        console.error('[markdown] renderer failed to load; showing plain text', cause);
      }
    );
  },
};
