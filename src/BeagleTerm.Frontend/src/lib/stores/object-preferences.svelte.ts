/**
 * Object output preferences (pipeline X-ray, two-way grids, Strata styles), contributed to Settings. The X-ray and
 * grid switches are listed under "Commands & widgets"; the styling ones are drawn by Settings → "Object styles"
 * (`shownOn: 'objects'`), which also shows the stylesheet's diagnostics.
 *
 * Imported eagerly (App.svelte) so the settings are listed before the first command runs.
 */
import { contributePreference } from '$lib/stores/preferences.svelte';

export const xrayEnabled = contributePreference({
  id: 'objects.xray',
  section: 'Objects',
  title: 'Pipeline X-ray',
  description:
    'Record what each stage of a pipeline emits (count, type, properties and the first rows), and which ' +
    'objects the next stage dropped, while the command runs. Shown as a strip above the result. Nothing is ' +
    'ever run twice to get it; only PowerShell stages are recorded, and only the first rows of each.',
  type: 'boolean',
  default: true,
});

export const gridEditing = contributePreference({
  id: 'objects.gridEditing',
  section: 'Objects',
  title: 'Editable grids',
  description:
    'Let a result grid select rows as $sel and edit cells that have a known Set- command (Set-Service, ' +
    'Rename-Item, Set-ItemProperty, …). Every edit shows the exact command and asks before it runs.',
  type: 'boolean',
  default: true,
});

/** How a result of objects is drawn. */
export type ObjectView = 'grid' | 'styled' | 'text';

export const defaultObjectView = contributePreference({
  id: 'objects.defaultView',
  section: 'Objects',
  title: 'Show results as',
  description: 'How a result of objects is drawn unless its type has its own choice below. Each result can be switched on its own.',
  type: 'enum',
  default: 'grid',
  values: [
    { value: 'grid', label: 'Grid', description: 'Sortable, filterable, selectable rows.' },
    { value: 'styled', label: 'Styled', description: 'Rows drawn through your object stylesheet (Strata CSS).' },
    { value: 'text', label: 'Text', description: 'Plain aligned columns, easy to copy.' },
  ],
  shownOn: 'objects',
});

/** The longest stylesheet Settings stores (the daemon refuses longer). */
export const MAX_STYLESHEET_CHARS = 48 * 1024;

export const objectStylesheet = contributePreference({
  id: 'objects.stylesheet',
  section: 'Objects',
  title: 'Object stylesheet',
  description: 'Strata CSS for styled results: one element per object, named by its type (Process, FileInfo, ServiceController), with its properties as attributes; one Cell per column.',
  type: 'string',
  default: '',
  maxLength: MAX_STYLESHEET_CHARS,
  shownOn: 'objects',
});

/** Per-type view choices, as JSON: `{ "System.ServiceProcess.ServiceController": "styled" }`. */
export const objectTypeViews = contributePreference({
  id: 'objects.typeViews',
  section: 'Objects',
  title: 'View per type',
  description: 'Which view each object type opens in.',
  type: 'string',
  default: '{}',
  maxLength: 16 * 1024,
  shownOn: 'objects',
});
