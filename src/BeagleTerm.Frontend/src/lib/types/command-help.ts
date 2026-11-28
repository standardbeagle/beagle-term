/**
 * `sm:command-help` — what the command bar's help popup shows for the command under the caret.
 * Mirrors `BeagleTerm.PowerShell.CommandHelpAtCursor` (camelCased on the wire). The daemon parses
 * the line and resolves the parameter (one source of truth for PowerShell's binding rules); the
 * frontend only renders.
 */
export interface ParameterHelp {
  name: string;
  type: string;
  mandatory: boolean;
  position: number | null;
  valueFromPipeline: boolean;
  isSwitch: boolean;
  aliases: string[];
  validValues: string[] | null;
  description: string | null;
}

export interface ParameterSetHelp {
  name: string;
  isDefault: boolean;
  syntax: string;
  parameters: ParameterHelp[];
}

export interface CommandHelpInfo {
  name: string;
  commandType: string;
  module: string | null;
  aliasOf: string | null;
  synopsis: string | null;
  description: string | null;
  path: string | null;
  parameterSets: ParameterSetHelp[];
  hasCommonParameters: boolean;
}

export interface CommandHelpAtCursor {
  command: CommandHelpInfo | null;
  activeParameter: string | null;
  positionalIndex: number | null;
  /**
   * The caret is on the command's name: the command is still being chosen. Past it, the command has been
   * entered and the popup is about the argument being typed. Absent from a daemon older than the field.
   */
  onCommandName?: boolean;
}
