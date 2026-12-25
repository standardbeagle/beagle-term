import { lazyModule } from '$lib/utils/lazy-module';

/**
 * Overlay components too heavy to parse at startup, loaded the first time one opens.
 *
 * Every one of these used to be in the main chunk, so each app launch parsed them before the
 * first prompt appeared, whether or not the user ever opened one:
 *
 * - FileEditor — the whole CodeMirror stack plus nine language packs (~800 KB minified).
 * - TreeViewer — the `yaml` parser behind the JSON/YAML/XML tree view.
 * - MarkdownViewer — marked + KaTeX + DOMPurify for a `/view` of a `.md` document.
 *
 * Markdown (marked + KaTeX + DOMPurify) for the agent chats is split the same way, but at the
 * renderer rather than the component: see `$lib/utils/markdown-renderer.svelte`.
 */
export const loadFileEditor = lazyModule(() => import('./FileEditor.svelte'));
export const loadTreeViewer = lazyModule(() => import('./viewers/TreeViewer.svelte'));
/** marked + KaTeX + DOMPurify: loaded the first time a Markdown file is viewed. */
export const loadMarkdownViewer = lazyModule(() => import('./viewers/MarkdownViewer.svelte'));

/**
 * Panels opened from a menu, never at startup: Settings (every settings page) and the Project panel.
 */
export const loadSettingsOverlay = lazyModule(() => import('./SettingsOverlay.svelte'));
export const loadProjectPanel = lazyModule(() => import('./project/ProjectPanel.svelte'));
/** The planning pages (components/plan/pages.ts), with their data and time axis. */
export const loadAddWork = lazyModule(() => import('./plan/AddWork.svelte'));
export const loadPlanHost = lazyModule(() => import('./plan/PlanHost.svelte'));
