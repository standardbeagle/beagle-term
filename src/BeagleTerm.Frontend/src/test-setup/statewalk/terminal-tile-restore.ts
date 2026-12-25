/**
 * tests/Statewalk/models/window/terminal-tile-restore.kdl against the window's desktop store, over the real message bus:
 * the user's part is the store's own calls (close a tab, open it again, close the tile, Retry), and this plays the host.
 */
import { desktopStore } from '$lib/stores/desktop.svelte';
import { hostRecovery } from '$lib/stores/host-recovery.svelte';
import { interruptions, QUIET_RETRY_DELAYS_MS } from '$lib/stores/interruptions.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { restoreStatus } from '$lib/stores/restore-status.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import type { Scenario, ScenarioHost } from './scenarios';

const SESSION = 'sm-tile';
const DAEMON = 'daemon-A';

interface Connect {
  correlationId: string;
  again: boolean;
  outcome?: 'up' | 'failed';
  /** The request for the host's processes that followed, and whether it was answered. */
  list?: { correlationId: string; answered: boolean };
  /** The window let the session go as it came up. */
  released?: boolean;
}

export const fixture = 'a-terminal-tile-to-bring-back';

export function start({ link, passTime }: ScenarioHost): Scenario {
  const [desktopId, tileId, terminalId] = [crypto.randomUUID(), crypto.randomUUID(), crypto.randomUUID()];
  const connects = new Map<string, Connect>();
  let term: 'Running' | 'Exited' | 'LostToRestart' | 'Unplaced' | 'Ended' = 'Running';
  /** The connect the current step is about: what the window sends during the step belongs to it. */
  let acting: string | null = null;
  let askingAgain = false;
  let restoreRequest = '';
  let reattachRequest = '';
  let userClosed = false;
  let offRecord = false;

  desktopStore.cleanup();
  sessionManagerStore.initialize();
  restoreStatus.reset();
  interruptions.reset();
  hostRecovery.reset();
  const toldBefore = new Set(notificationStore.notifications.map((n) => n.id));

  /** The host answers after the window's own step is over, as it would. */
  const answer = (type: string, payload: Record<string, unknown>) => queueMicrotask(() => link.deliver({ type, payload }));

  link.sent = ({ type, payload }) => {
    const correlationId = String(payload.correlationId);
    const connect = acting ? connects.get(acting) : undefined;
    switch (type) {
      case 'desktop:restore': restoreRequest = correlationId; break;
      case 'desktop:reattach': reattachRequest = correlationId; break;
      case 'desktop:removeProcess': if (payload.processId === tileId) offRecord = true; break;
      case 'sm:connect':
        if (!acting) throw new Error('a connect nobody asked for');
        connects.set(acting, { correlationId, again: askingAgain });
        break;
      case 'sm:list-processes':
        if ((payload.verify as { id: string }[] | undefined)?.some((r) => r.id === terminalId) && connect) {
          connect.list = { correlationId, answered: false };
        }
        break;
      case 'sm:disconnect':
        if (connect && !connect.list) connect.released = true;
        if ((payload.ending as { daemonProcessId?: string } | undefined)?.daemonProcessId === terminalId) end();
        answer('sm:disconnected', { correlationId, sessionManagerId: payload.sessionManagerId, retained: false });
        break;
      case 'process:kill':
        if (payload.processId === terminalId) end();
        answer('process:killed', { correlationId, processId: payload.processId });
        break;
    }
  };

  function end() {
    if (term === 'Running') term = 'Ended';
  }

  const record = () => ({
    id: desktopId, name: 'Desktop 1', sortOrder: 0, isActive: true, foregroundProcessId: tileId, attachments: [],
    processes: [{
      id: tileId, name: 'htop', type: 'pty', command: 'htop', args: [], state: 'running', isForeground: true,
      daemonProcessId: terminalId, daemonInstanceId: DAEMON, sessionKey: tileId
    }]
  });

  desktopStore.initialize();
  link.deliver({ type: 'sm:active-list', payload: { sessionManagers: [] } });

  const current = () => connects.get(acting!)!;
  const tileOnTab = () => desktopStore.desktops.find((d) => d.id === desktopId)?.processes.find((p) => p.id === tileId);

  function listAnswer(payload: Record<string, unknown>) {
    const list = current().list!;
    list.answered = true;
    link.deliver({ type: 'sm:processes', payload: { sessionManagerId: SESSION, daemonInstanceId: DAEMON, processes: [], ...payload, correlationId: list.correlationId } });
  }

  function verdict(v: string) {
    listAnswer({ verdicts: { [terminalId]: { verdict: v, ...(v === 'daemon-restarted' ? { daemonInstanceId: 'daemon-B' } : {}) } } });
  }

  function connectState(instance: string): string {
    const c = connects.get(instance);
    if (!c) return 'Unasked';
    if (!c.outcome) return c.again ? 'AskedAgain' : 'Out';
    if (c.outcome === 'failed') return c.again ? 'FailedAgain' : 'Failed';
    if (c.list) return `${c.list.answered ? 'Answered' : 'Listing'}${c.again ? 'Again' : ''}`;
    return c.released ? 'Released' : 'LandedAway';
  }

  const told = () => notificationStore.notifications.some((n) => !toldBefore.has(n.id) && n.title === 'The terminal may still be running');

  function tile(): string {
    if (offRecord) return userClosed ? (told() ? 'ClosedTold' : 'Closed') : 'Forgotten';
    if (told()) return 'told of a terminal that nobody closed';
    if (tileOnTab()) return 'OnTab';
    return connects.size === 0 ? 'Recorded' : 'Away';
  }

  function face(): string {
    const shown = tileOnTab();
    const unchecked = restoreStatus.verifyFailures.some((f) => f.desktopId === desktopId);
    if (!shown) return unchecked ? 'Off, but reported as unchecked' : 'Off';
    const executions = desktopStore.executionsForDesktop(desktopId);
    const live = executions.filter((e) => !e.lostSessionId && e.outputs.some((o) => o.type === 'pty'));
    const awaited = [...connects.keys()].map(connectState).some((s) => ['Out', 'AskedAgain', 'Listing', 'ListingAgain'].includes(s));
    if (restoreStatus.connectFailure(tileId)) return live.length > 0 || awaited ? 'FalseAlarm' : 'NotConnected';
    if (live.length > 0 && shown.connectionStatus) return `Live, but says '${shown.connectionStatus}'`;
    if (live.length > 0 && unchecked) return 'Live, but reported as unchecked';
    if (live.length > 0) return live.length === 1 ? 'Live' : `${live.length} terminals`;
    if (executions.some((e) => e.lostSessionId === terminalId)) return unchecked ? 'Lost, but reported as unchecked' : 'Lost';
    if (interruptions.isRecovering(terminalId)) return unchecked ? 'Unsure, but reported as unchecked' : 'Unsure';
    if (unchecked) return 'CheckFailed';
    return awaited ? 'Waiting' : 'waiting for nothing';
  }

  return {
    perform(action, instance) {
      acting = instance === 'one' || instance === 'two' ? instance : null;
      askingAgain = false;
      switch (action) {
        case 'restores':
          link.deliver({
            type: 'desktop:restored',
            payload: {
              correlationId: restoreRequest,
              desktops: [record(), { id: crypto.randomUUID(), name: 'Desktop 2', sortOrder: 1, isActive: false, foregroundProcessId: null, processes: [], attachments: [] }]
            }
          });
          return true;
        case 'reopens':
          desktopStore.reattachDesktop(desktopId);
          link.deliver({ type: 'desktop:reattached', payload: { correlationId: reattachRequest, id: desktopId, desktops: [record()] } });
          return true;
        case 'retries':
          restoreStatus.retryConnect(tileId, true);
          return true;
        case 'checksAgain':
          askingAgain = true;
          restoreStatus.retryVerify(restoreStatus.verifyFailures.find((f) => f.desktopId === desktopId)!.id);
          return true;
        case 'checksAgainItself':
          askingAgain = true;
          passTime(QUIET_RETRY_DELAYS_MS[0]);
          return true;
        case 'closeTab':
          desktopStore.closeDesktop(desktopId);
          return true;
        case 'close':
        case 'closeWhileConnecting':
        case 'closeNotConnected':
        case 'closeNotConnectedLinked':
          userClosed = true;
          desktopStore.killProcess(desktopId, tileId);
          return true;
        case 'lands':
        case 'landsAway':
        case 'landsForNobody':
          current().outcome = 'up';
          link.deliver({
            type: 'sm:connected',
            payload: { correlationId: current().correlationId, sessionManagerId: SESSION, connectionKey: 'local', daemonInstanceId: DAEMON, cwd: '/', env: {}, shell: 'pwsh' }
          });
          return true;
        case 'fails':
        case 'failsAgain':
        case 'failsBesideOther':
        case 'failsUnseen':
        case 'failsForClosed':
        case 'failsForClosedLinked':
          current().outcome = 'failed';
          link.deliver({ type: 'sm:error', payload: { correlationId: current().correlationId, error: 'the session could not be started' } });
          return true;
        case 'answersRunning':
        case 'answersNobody':
          listAnswer({ processes: [{ id: terminalId, kind: 'pty', state: 'running' }] });
          return true;
        case 'answersExited':
          verdict('exited');
          return true;
        case 'answersLost':
          verdict('daemon-restarted');
          return true;
        case 'answersUnsure':
          // As an older host answers: it has no word about the terminal at all.
          listAnswer({});
          return true;
        case 'checkFails':
        case 'checkFailsForNobody':
          current().list!.answered = true;
          link.deliver({ type: 'sm:error', payload: { correlationId: current().list!.correlationId, sessionManagerId: SESSION, error: 'the list could not be read' } });
          return true;
        case 'exits':
          term = 'Exited';
          return true;
        case 'restarted':
          term = 'LostToRestart';
          return true;
        case 'misplaced':
          term = 'Unplaced';
          return true;
        default:
          return false;
      }
    },
    observe(instance) {
      switch (instance) {
        case 'tile': return tile();
        case 'one':
        case 'two': return connectState(instance);
        case 'face': return face();
        case 'term': return term;
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
