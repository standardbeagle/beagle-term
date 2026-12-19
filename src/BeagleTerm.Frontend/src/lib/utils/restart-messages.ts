/**
 * The restart family's coalesced wording (`notification-coalesce.ts`): reconnected, lost, not
 * restarted after a replace. (Interrupted and daemon restarted / stopped are no longer toasts: the
 * pane marker and the Inbox say them, and the history keeps one entry per host.) An upgrade lands on every
 * host at once; each summary says the whole burst once, naming the hosts, and a single report
 * keeps its own sentence. One module so the family reads alike wherever it is raised.
 */
import { memberCount, nameList, plural, type CoalesceSummary } from './notification-coalesce';

const labelsOf = (members: Parameters<CoalesceSummary>[0]) => nameList(members.map((m) => m.label));

/** Panes a requested replace could not bring back. Every one is a failure, listed by host. */
export const summarizeReplaceRestart: CoalesceSummary = (members) => {
  const n = memberCount(members);
  if (members.length === 1) {
    return {
      title: 'Not restarted after the replace',
      message: `${n === 1 ? 'A pane' : `${n} panes`} on ${members[0].label} could not be restarted: ${members[0].detail ?? ''}`
    };
  }
  return {
    title: 'Not restarted after the replace',
    message: `${plural(n, 'pane')} on ${labelsOf(members)} could not be restarted.`
  };
};

/** Hosts reconnected, with the sessions each brought back. */
export const summarizeReconnected: CoalesceSummary = (members) => {
  const n = memberCount(members);
  const sessions = `${n} ${n === 1 ? 'session' : 'sessions'} restored`;
  if (members.length === 1) return { title: 'Reconnected', message: `Reconnected to ${members[0].label} \u2014 ${sessions}` };
  return { title: `Reconnected to ${members.length} hosts`, message: `Reconnected to ${labelsOf(members)} \u2014 ${sessions}` };
};

/** Sessions found gone on reconnect. */
export const summarizeLost: CoalesceSummary = (members) => {
  const n = memberCount(members);
  return {
    title: 'Session lost',
    message: `${n} ${n === 1 ? 'session' : 'sessions'} lost on ${labelsOf(members)}`
  };
};
