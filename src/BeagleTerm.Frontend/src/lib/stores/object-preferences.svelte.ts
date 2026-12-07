/**
 * Object output preferences (pipeline X-ray, two-way grids), contributed to Settings → "Commands & widgets".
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
