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
type RichRender = (content: string, limits?: import('./markdown').RichBlockLimits) => string;

let render = $state.raw<Render | null>(null);
let renderSurface = $state.raw<Render | null>(null);
let renderRich = $state.raw<RichRender | null>(null);
let renderPlan = $state.raw<((content: string) => string | null) | null>(null);
let error = $state<string | null>(null);

const load = lazyModule(() => import('./markdown'));
const loadRichBlocks = lazyModule(() => import('./rich-blocks'));

export const markdownRenderer = {
  /** Renders sanitized HTML once loaded; null until then, and after a failed load. */
  get render(): Render | null {
    return render;
  },
  /** The surfaces' stricter renderer (`renderSurfaceMarkdown`); null until loaded. */
  get renderSurface(): Render | null {
    return renderSurface;
  },
  /** The renderer that leaves nothing out, or says null where it would (`renderPlan`); null until loaded. */
  get renderPlan(): ((content: string) => string | null) | null {
    return renderPlan;
  },
  /**
   * The rich renderer (`renderNoticeMarkdown`: surface rules, https/data images, drawn trees, and
   * placeholders for ```mermaid / ```chart that `hydrate` draws); null until loaded.
   */
  get renderRich(): RichRender | null {
    return renderRich;
  },
  /**
   * Draws the ```mermaid / ```chart placeholders `renderRich` left under `root`. Loads the drawing
   * module (and mermaid) only when there is one. Returns the cleanup; a failed load leaves each
   * block showing its source.
   */
  hydrate(root: HTMLElement): () => void {
    if (!root.querySelector('.md-rich[data-rich]')) return () => {};
    let live = true;
    let cleanup: (() => void) | null = null;
    loadRichBlocks().then(
      (module) => {
        if (live) cleanup = module.hydrateRichBlocks(root);
      },
      (cause: unknown) => {
        console.error('[markdown] diagram renderer failed to load; showing block sources', cause);
        for (const el of root.querySelectorAll<HTMLElement>('.md-rich[data-rich]')) el.dataset.richState ??= 'unavailable';
      }
    );
    return () => {
      live = false;
      cleanup?.();
    };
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
        renderRich = module.renderNoticeMarkdown;
        renderPlan = module.renderPlan;
        error = null;
      },
      (cause: unknown) => {
        error = describeLoadError(cause);
        console.error('[markdown] renderer failed to load; showing plain text', cause);
      }
    );
  },
};
