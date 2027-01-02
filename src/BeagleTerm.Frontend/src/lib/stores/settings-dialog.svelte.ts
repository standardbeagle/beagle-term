import { telemetryStore } from './telemetry.svelte';

/**
 * Whether the Settings screen is open, and what it should show when it opens. One flag in one
 * place (like `reportDialog`), so the status-bar ⚙, a slash command or a widget's own ⚙ can open
 * it — a widget straight at its own settings — without threading a callback through the tree.
 */

/** The categories of the Settings screen that can be opened directly. */
export type SettingsCategory = 'general' | 'appearance' | 'privacy' | 'secrets' | 'claude' | 'proof' | 'remote' | 'shell' | 'objects' | 'addons' | 'commands';

export interface SettingsOpenRequest {
  category?: SettingsCategory;
  /** Pre-filled search over contributed settings. Implies the "Commands & widgets" category. */
  query?: string;
  /** With `addons`: the item to open, by its id. */
  item?: string;
}

let open = $state(false);
let category = $state<SettingsCategory | undefined>(undefined);
let query = $state<string | undefined>(undefined);
let item = $state<string | undefined>(undefined);
/** Bumped on every open, so a screen that is already up re-applies a new request. */
let request = $state(0);

export const settingsDialog = {
  get isOpen() { return open; },
  get category() { return category; },
  get query() { return query; },
  get item() { return item; },
  get request() { return request; },

  open(req: SettingsOpenRequest = {}) {
    telemetryStore.note('panel.settings');
    query = req.query;
    item = req.item;
    category = req.category ?? (req.query !== undefined ? 'commands' : undefined);
    request += 1;
    open = true;
  },
  close() {
    open = false;
  },
  toggle() {
    if (open) this.close();
    else this.open();
  }
};
