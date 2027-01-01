/** Which of Claude's Bash commands each connected host lets run unasked (`commandPolicy:list`, docs/features/command-approval.md). */
import { createHostDutyStore } from './host-duty.svelte';

export interface CommandPolicy {
  on: boolean;
  /** The user's own blocklist entries: `command` or `command => what to do instead`. */
  own: string[];
  /** `advice`: a command it covers is refused with it. Without, the user is asked. */
  builtIn: { what: string; advice?: string | null }[];
  /** Why the host's file does not count as it is written. */
  problem?: string | null;
}

/** One connected host's answer, or why there is none. */
export interface CommandPolicyHost {
  hostKey: string;
  label: string;
  result?: CommandPolicy | null;
  error?: string | null;
  /** Its session server is too old to be asked. */
  unsupported?: boolean;
}

const duty = createHostDutyStore<CommandPolicyHost>('commandPolicy:list');

export const commandApproval = {
  get hosts() { return duty.hosts; },
  start: duty.start,
  /** The refusal, or null. */
  set: (hostKey: string, change: { on?: boolean; own?: string[] }) => duty.act('commandPolicy:set', hostKey, change),
  resetForTests: duty.resetForTests
};
