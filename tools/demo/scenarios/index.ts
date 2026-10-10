import type { Scenario } from '../lib/types';
import { clearSurvivesReload } from './clear-survives-reload';
import { escapeScopedViewer } from './escape-scoped-viewer';
import { failedConnectKeepsTab } from './failed-connect-keeps-tab';
import { formatTableStreaming } from './format-table-streaming';
import { launcherCommand } from './launcher-command';
import { mergeConflictUi } from './merge-conflict-ui';
import { profileDelete } from './profile-delete';
import { runningCommandSurvivesReload } from './running-command-survives-reload';
import { spawnWhileBusy } from './spawn-while-busy';
import { wrongTabCommand } from './wrong-tab-command';

/**
 * Every scenario, in the order `--all` runs them. Registration is explicit so `--list` and the
 * report order are stable, and a file that is not listed here is visibly not part of the set.
 *
 * `failed-connect-keeps-tab` is last on purpose: its final step makes the backend attempt a
 * connection to a WSL distro that does not exist, and nothing should run behind that.
 */
export const scenarios: Scenario[] = [
  wrongTabCommand,
  launcherCommand,
  escapeScopedViewer,
  runningCommandSurvivesReload,
  mergeConflictUi,
  profileDelete,
  spawnWhileBusy,
  formatTableStreaming,
  clearSurvivesReload,
  failedConnectKeepsTab,
];
