/**
 * Which messages may reach the backend LATE: the one place that decides it.
 *
 * While the page's link to the backend is down, a message is either held and delivered when the
 * link is back, or refused at once (`MessageBridge.send`). Holding used to be the rule for all of
 * them, with no limit on age, so a page left open on a sleeping computer typed its last keystrokes
 * into whatever was at the prompt hours later, and killed what had been started since.
 *
 * A message belongs in {@link LATE_SAFE} when delivering it minutes or hours later does exactly
 * what the user would still want: it states how something now IS (a layout row, a preference, a
 * size), it only reads or watches, or its caller is still waiting for the answer and withdraws it
 * on giving up (`rpc.ts` discards what it has settled).
 *
 * It does NOT belong there when it acts on a moment: input and keystrokes, signals, kills, starts,
 * cancels, command execution, shutdowns, answers that grant something. Those are refused, and the
 * caller is told.
 *
 * A type nobody classified is refused. That is the safe side: the cost of a missing line here is an
 * error the user sees and can retry, never an act at the wrong time.
 */
export const LATE_SAFE: ReadonlySet<string> = new Set([
  // State the page has already shown as saved. The newest write wins, in order.
  'ui:pref:set',
  'desktop:create', 'desktop:close', 'desktop:rename', 'desktop:reorder', 'desktop:setHomeHost',
  'desktop:setActive', 'desktop:setForeground', 'desktop:setPlacement', 'desktop:setDockColumns',
  'desktop:addProcess', 'desktop:removeProcess', 'desktop:updateProcess', 'desktop:moveProcess',
  'desktop:recordAttachment', 'desktop:forgetAttachment',
  'session:rename', 'history:add',
  'attention:request', 'attention:clear',
  'notification:dismiss', 'notification:dismissAll',
  'post:read', 'post:dismiss', 'post:snooze',
  'telemetry:note', 'diag:clientError', 'diag:inputLatency', 'motion:input', 'formats:report',

  // What a terminal on screen is: its size, whether it is in front, what it has taken in.
  'process:attach', 'acp:attach', 'process:resize', 'process:ack-output', 'process:foreground', 'process:background',
  'pty:foreground', 'pty:background', 'pty:detach',
  'session:reconcile',

  // Words for a reader, sent by a caller that shows them as unsent if it gives up.
  'msg:send', 'post:answer', 'chat:prompt', 'delivery:give',

  // Starting or stopping to watch.
  'process:watch', 'process:unwatch', 'filetree:watch', 'filetree:unwatch', 'forward:watch', 'forward:unwatch',
  'chat:watch', 'chat:unwatch', 'screen:watch', 'screen:unwatch',
  'config:trace:subscribe', 'db:close', 'db:schema',

  // Asking the backend what is still open.
  'auth:resync', 'secret:consentPending',

  // Connecting a session the caller is waiting for: the same key answers with the same session.
  'sm:connect', 'connection:attach', 'desktop:restore', 'desktop:reattach',

  // Reads.
  'acp:agents', 'acp:queue', 'acp:reviewRules', 'addon:hooked', 'addon:list', 'addon:offers', 'backlog:list', 'backlog:listSources', 'bashMode:status',
  'browser:profiles', 'browser:proxy', 'build:status', 'chat:list', 'chat:terminalRead', 'check:get', 'check:list',
  'connection:getLocalHolder', 'connection:getLocalServer', 'connection:listSessions',
  'connection:disconnects', 'connection:replaceFlows', 'connection:replacePreview', 'connection:resolve',
  'connections:list', 'connections:resolve', 'copilot:transcript',
  'delivery:given', 'desktop:consoleRead', 'desktop:list', 'desktop:shutdownPreview', 'env:list', 'feedback:preview',
  'claudeconv:list', 'file:read', 'files:download', 'filetree:list', 'filetree:stat',
  'forward:list',
  'getBackgroundOutput', 'getEnvironment', 'getHistory', 'git:worktree:list',
  'history:recent', 'host:resources', 'hosts:list', 'listBackgroundProcesses', 'listJobs',
  'modules:list', 'modules:search', 'notice:list', 'notification:list', 'objects:style-check', 'plugins:list',
  'goal:history', 'goal:list', 'plan:accounts', 'plan:attention', 'plan:backlog', 'plan:machines', 'plan:overview', 'plan:work',
  'post:get', 'post:list', 'post:roundDiff', 'service:list',
  'process:listActivity', 'process:look', 'process:messages', 'process:place', 'process:preview', 'process:promptCaches',
  'process:resolve-path', 'process:unplaced', 'process:describe-work', 'process:thread-diff', 'process:thread-hint',
  'profile:detect-docker', 'profile:detect-wsl', 'profile:list', 'project:identify', 'project:list', 'project:summary',
  'prompt:get', 'psremote:list-sessions', 'pty:resolveCommand', 'pty:resolveLaunch',
  'remote:devices', 'remote:hostDevices', 'remote:hostWebHosts', 'remote:status', 'report:preview',
  'savedScreens:get', 'screen:commands', 'secret:list', 'secret:resolveHost', 'secret:usage', 'serve:detect', 'shell:list', 'shutdown:status', 'signin:status', 'start:found',
  'sm:children', 'sm:command-help', 'sm:completions', 'sm:enhance-preview', 'sm:enhance-rules', 'sm:form-build', 'sm:form-explain', 'sm:form-read',
  'sm:get-history', 'sm:grid-editable', 'sm:grid-select', 'sm:grid-styled', 'sm:history-search',
  'sm:launch-check', 'sm:list-active', 'sm:list-processes', 'sm:list-prompts',
  'status:list', 'surface:getArchived', 'surface:list', 'surface:listArchive',
  'telemetry:log', 'telemetry:preview', 'telemetry:status',
  'ui:pref:get', 'update:check', 'update:get', 'view:readFile', 'webdevice:pending', 'workspace:doctor'
]);

export function safeToDeliverLate(type: string): boolean {
  return LATE_SAFE.has(type);
}

/**
 * What became of a message: handed to the link, held for its return, `refused` because it must not
 * arrive late, or `full` because the hold is at its limit. The last two never reach the backend.
 */
export type SendOutcome = 'sent' | 'queued' | 'refused' | 'full';

/** True when the message will never reach the backend. Anything else, a test double's `undefined` included, is not proof. */
export function neverSent(outcome: unknown): boolean {
  return outcome === 'refused' || outcome === 'full';
}

/** The `code` a locally refused message's error reply carries, so a caller can tell it from a host's refusal. */
export const LINK_DOWN_CODE = 'link-down';

export interface SendRefusal {
  type: string;
  outcome: 'refused' | 'full';
  /** Nobody else will say it: not a request whose caller is told, and not the page's own traffic. */
  tellUser: boolean;
}

/** Refused traffic the user did not start: telling them about it would only be noise. */
const PAGE_OWN: ReadonlySet<string> = new Set([
  'rpc:cancel', 'browser:telemetry', 'browser:result', 'window:callResult', 'closeSession',
  'pty:iframe:release', 'pty:iframe:postMessage'
]);

/** Acts whose refusal shows where they were made: a block's or a chat's own error line. */
const SHOWN_IN_PLACE = /^(sm:exec|process:spawn|process:attach|acp:.*)$/;

export function refusalOf(type: string, outcome: 'refused' | 'full', payload: unknown): SendRefusal {
  const p = (payload ?? {}) as Record<string, unknown>;
  // `rpc.ts` sends its id under both spellings, and settles its caller from `send`'s outcome.
  const request = typeof p.correlationId === 'string' && p.correlationId !== '' && p.correlationId === p.requestId;
  return { type, outcome, tellUser: !request && !PAGE_OWN.has(type) && !SHOWN_IN_PLACE.test(type) };
}

const REFUSED_TEXT = 'Not sent: the link to the BeagleTerm backend is down.';

/**
 * The error the backend would have answered with, for the messages whose senders listen for one
 * rather than reading `send`'s outcome: a refused act then ends the way a failed one does.
 */
export function refusalReply(type: string, payload: unknown): { type: string; payload: Record<string, unknown> } | null {
  const p = (payload ?? {}) as Record<string, unknown>;
  const error = { error: REFUSED_TEXT, code: LINK_DOWN_CODE };
  switch (type) {
    case 'process:input':
    case 'process:kill':
    case 'process:spawn':
    case 'process:attach':
      return { type: 'process:error', payload: { ...error, processId: p.processId, correlationId: p.correlationId } };
    case 'sm:exec':
      return { type: 'sm:exec:error', payload: { ...error, sessionManagerId: p.sessionManagerId, executionId: p.executionId } };
    case 'acp:input':
    case 'acp:create':
    case 'acp:attach':
    case 'acp:abort':
    case 'acp:permissionResponse':
    case 'acp:setConfigOption':
      return {
        type: 'acp:error',
        payload: { ...error, sessionId: p.sessionId ?? null, correlationId: p.correlationId, requestId: p.requestId }
      };
    default:
      return null;
  }
}
