/**
 * tests/Statewalk/models/window/interview-send.kdl against the real interview sessions. This plays the panel, which
 * shows one of two interviews at the same round, and the host's answer to a press.
 */
import { interviewState, type SendTicket } from '$lib/components/surfaces/interview/interview-state.svelte';
import { readInterview } from '$lib/components/surfaces/interview/interview-model';
import type { Scenario } from './scenarios';

export const fixture = 'two-interviews-at-one-round';

const asked = (id: string) => readInterview({
  app: 'beagle-interview/1', status: 'asking', round: 1, title: id, questions: [{ id, title: `${id}?`, kind: 'text' }]
});

export function start(): Scenario {
  interviewState.reset();
  let shown: 'first' | 'second' = 'first';
  let first = asked('first');
  const show = () => interviewState.prepare(shown, shown === 'first' ? first : asked('second'));
  interviewState.prepare('second', asked('second'));
  show();
  let ticket: SendTicket | null = null;
  let stale = false;

  const press = () => {
    ticket = interviewState.beginSend(shown);
    stale = false;
  };
  const answer = (how: (t: SendTicket) => void) => {
    how(ticket!);
    ticket!.over();
    ticket = null;
  };

  const actions: Record<string, () => void> = {
    switchAway() { shown = 'second'; show(); },
    switchBack() { shown = 'first'; show(); },
    press,
    pressAfterRefusal: press,
    accepted() { answer((t) => t.accepted()); },
    acceptedStale() { answer((t) => t.accepted()); },
    refused() { answer((t) => t.refused('The host refused it.')); },
    askedAnew() {
      first = asked('again');
      stale = true;
      show();
    }
  };

  return {
    perform(action) {
      const act = actions[action];
      if (!act) return false;
      act();
      return true;
    },
    observe(instance) {
      if (instance === 'panel') return shown === 'first' ? 'First' : 'Second';
      const s = interviewState.get(instance === 'other' ? 'second' : 'first')!;
      if (instance === 'other') return s.sentRound === 0 && !s.sending ? 'Untouched' : 'MarkedSent';
      if (s.sending) return interviewState.beginSend('first') ? 'Other(it took a second answer)' : stale ? 'SendingStale' : 'Sending';
      if (s.sentRound === 1) return 'Sent';
      return s.refused ? 'Refused' : 'Open';
    }
  };
}
