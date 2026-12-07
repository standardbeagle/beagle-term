/**
 * The open command form, if any: one place so the command bar's shortcut, a block's "Form" action, the help popup
 * and an agent's `command` surface all open the same form. Holds only what the form needs to start; the form reads
 * the command from the session itself.
 */
export interface CommandFormRequest {
  /** A command name, or a typed line to open prefilled from. */
  command?: string;
  line?: string;
  /** The session that reads the command and runs the line. */
  sessionManagerId?: string;
}

let current = $state<CommandFormRequest | null>(null);
let serial = $state(0);

export const commandForm = {
  get request(): CommandFormRequest | null { return current; },
  /** Bumped per open, so opening the same command again starts fresh. */
  get serial(): number { return serial; },
  open(request: CommandFormRequest) {
    if (!request.command?.trim() && !request.line?.trim()) return;
    current = request;
    serial += 1;
  },
  close() {
    current = null;
  },
};
