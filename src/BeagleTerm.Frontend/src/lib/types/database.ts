export type DatabaseScalar =
  | { type: 'null' }
  | { type: 'integer'; value: string }
  | { type: 'float'; value: number }
  | { type: 'text'; value: string }
  | { type: 'blob'; base64: string; size: number; truncated: boolean };

export interface DatabaseQueryResult {
  columns: string[];
  rows: DatabaseScalar[][];
  truncated?: boolean;
}

export interface DatabaseColumnSchema {
  name: string;
  dataType: string;
  nullable: boolean;
  primaryKey?: boolean;
}

export interface DatabaseObjectSchema {
  name: string;
  kind: 'table' | 'view';
  columns: DatabaseColumnSchema[];
}

export interface DatabaseSchema { objects: DatabaseObjectSchema[] }

export type DatabaseErrorCode = 'CapabilityUnavailable' | 'DatabaseError';
export interface DatabaseFailure { code: DatabaseErrorCode; message: string }

export interface DatabaseRequestMap {
  'db:connect': { sessionId: string; correlationId: string; connection: string };
  'db:query': { sessionId: string; correlationId: string; handle: string; sql: string };
  'db:schema': { sessionId: string; correlationId: string; handle: string };
  'db:detach': { sessionId: string; correlationId: string; handle: string };
}

export interface DatabaseResponseMap {
  'db:connected': { sessionId: string; correlationId: string; handle: string };
  'db:result': { sessionId: string; correlationId: string; result: DatabaseQueryResult };
  'db:schema:result': { sessionId: string; correlationId: string; schema: DatabaseSchema };
  'db:detached': { sessionId: string; correlationId: string };
  'db:error': { sessionId: string; correlationId: string; error: DatabaseFailure };
}

export type DatabaseRequestType = keyof DatabaseRequestMap;
export type DatabaseResponseType = keyof DatabaseResponseMap;
