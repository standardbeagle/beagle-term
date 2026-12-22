// PowerShell Job types and PowerShell Module types

// PowerShell Job types
export type JobState =
  | 'NotStarted'
  | 'Running'
  | 'Completed'
  | 'Failed'
  | 'Stopped'
  | 'Blocked'
  | 'Suspended'
  | 'Disconnected'
  | 'Suspending'
  | 'Stopping';

export interface PowerShellJob {
  id: number;
  instanceId: string;
  name: string;
  state: JobState;
  hasMoreData: boolean;
  command?: string;
  startTime?: string;
  endTime?: string;
  /** The user has seen how it ended; kept with the record by who holds it. Absent from an older host: not seen. */
  seen?: boolean;
  /** The session manager that owns this job; controls are addressed to it. */
  sessionManagerId?: string;
}

export interface JobDiscoveredPayload {
  sessionManagerId?: string;
  sessionId?: string;
  id: number;
  instanceId: string;
  name: string;
  state: JobState;
  hasMoreData: boolean;
  command?: string;
  startTime?: string;
  endTime?: string;
}

export interface JobStateChangedPayload {
  instanceId: string;
  state: JobState;
  hasMoreData: boolean;
  endTime?: string;
}

export interface JobRemovedPayload {
  instanceId: string;
}

export interface JobOutputPayload {
  instanceId: string;
  output: unknown[];
  errors: string[];
  warnings: string[];
  hasMoreData: boolean;
  /**
   * Entries the server discarded because the job exceeded its retention cap, since the last
   * read. >0 means this is the retained head of the job's output, not all of it.
   */
  droppedCount?: number;
  /** Cursor reads only: pass this as `after` to get what comes next. */
  next?: JobOutputCursor | null;
  /** Cursor reads only: the job's total discarded entries — replace, do not add. */
  droppedTotal?: number | null;
}

/** A reader's position in a job's output: entries of each stream it has already been given. */
export interface JobOutputCursor {
  output: number;
  errors: number;
  warnings: number;
}

export interface JobListPayload {
  sessionManagerId?: string;
  jobs: PowerShellJob[];
}

// PowerShell Module types
export interface PSModule {
  name: string;
  version: string;
  description: string;
  author: string;
  moduleType: 'Script' | 'Binary' | 'Manifest' | 'Cim';
  path: string;
  isLoaded: boolean;
  exportedCommands: string[];
  requiredModules: string[];
  compatiblePSEditions: string[];
  repositorySourceLocation?: string;
}

export interface ModulesListPayload {
  modules: PSModule[];
  error?: string;
}

export interface ModuleImportPayload {
  name: string;
  version?: string;
}

export interface ModuleImportResultPayload {
  name: string;
  success: boolean;
  error?: string;
}

export interface ModuleInstallPayload {
  name: string;
  version?: string;
  scope?: 'CurrentUser' | 'AllUsers';
}

export interface ModuleInstallResultPayload {
  name: string;
  success: boolean;
  installedVersion?: string;
  /** `"Name version"` for each dependency installed along with the module. */
  installedDependencies?: string[];
  error?: string;
}

export interface ModuleUpdatePayload {
  name: string;
}

export interface ModuleUpdateResultPayload {
  name: string;
  success: boolean;
  newVersion?: string;
  /** True when the host already had the gallery's latest version and nothing was installed. */
  alreadyCurrent?: boolean;
  installedDependencies?: string[];
  error?: string;
}

export interface ModuleRemovePayload {
  name: string;
  version?: string;
}

export interface ModuleRemoveResultPayload {
  name: string;
  success: boolean;
  error?: string;
}

export interface ModuleSearchPayload {
  query: string;
}

export interface ModuleSearchResultPayload {
  results: PSModuleGalleryResult[];
  error?: string;
}

export interface PSModuleGalleryResult {
  name: string;
  version: string;
  description: string;
  author: string;
  publishedDate: string;
  downloadCount: number;
  isInstalled: boolean;
}
