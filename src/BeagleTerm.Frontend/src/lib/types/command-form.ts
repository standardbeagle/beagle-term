/** A command as a form, as the daemon reads it (`sm:form-read` → CommandFormReader). */
export type FormKind =
  | 'switch' | 'bool' | 'integer' | 'number' | 'enum' | 'string' | 'path' | 'datetime'
  | 'credential' | 'securestring' | 'scriptblock' | 'hashtable' | 'expression';

export interface CommandFormParameter {
  name: string;
  kind: FormKind;
  type: string;
  isArray: boolean;
  mandatory: boolean;
  position: number | null;
  valueFromPipeline: boolean;
  valueFromPipelineByPropertyName: boolean;
  isDynamic: boolean;
  aliases: string[];
  validValues: string[] | null;
  multiple: boolean;
  min: number | null;
  max: number | null;
  minLength: number | null;
  maxLength: number | null;
  pattern: string | null;
  allowEmpty: boolean;
  default: string | null;
  description: string | null;
}

export interface CommandFormSet {
  name: string;
  isDefault: boolean;
  parameters: CommandFormParameter[];
}

export interface CommandExample {
  title: string | null;
  code: string;
  remarks: string | null;
}

export interface CommandFormSchema {
  name: string;
  commandType: string;
  module: string | null;
  synopsis: string | null;
  description: string | null;
  parameterSets: CommandFormSet[];
  examples: CommandExample[];
  hasCommonParameters: boolean;
  hasDynamicParameters: boolean;
  noParameters: boolean;
}

/** One parameter's value as the builder reads it. */
export type FormValue =
  | string | number | boolean | Array<string | number>
  | { $sel: true }
  | { $expr: string };

export interface FormBuild {
  commandLine: string;
  missing: string[];
  problems: { parameter: string; message: string }[];
  usesSelection: boolean;
  ready: boolean;
}
