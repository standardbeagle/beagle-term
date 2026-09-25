/**
 * State and flow of one open database browser: connect → schema → queries → close.
 *
 * It lives here rather than inside `DatabaseBrowser.svelte` so the flow is testable without a
 * DOM (vitest renders components with the server build, where `onMount` never runs); the
 * component is a view over one instance and calls `open()` / `dispose()` from its lifecycle.
 *
 * The connection is the daemon's and it is DESTROYED, not released, when the browser goes away
 * — a db connection is in the tmux rule's "watcher, db connection, file watch" class, so
 * `dispose()` sends `db:close` whatever the reason for the unmount. Nothing here survives a page
 * reload, by design for now: the daemon's idle sweep reclaims a connection a reload could not
 * close.
 *
 * `connectionUnavailable` from any request means the daemon no longer holds the id (a daemon
 * restart wipes them all; the idle sweep takes one after 10 minutes). The browser still has the
 * path, so it reconnects and retries that request ONCE, transparently. A second failure is shown.
 */

import { flushSync } from 'svelte';
import {
  createDatabaseClient,
  DatabaseError,
  selectAllSql,
  type DatabaseClient
} from '$lib/stores/database-client';
import type { DatabaseQueryResult, DatabaseSchema } from '$lib/types/database';

export class DatabaseBrowserModel {
  readonly path: string;
  /** The owning session-manager id, or null for the GUI's local session. */
  readonly sessionManagerId: string | null;

  connectionId = $state<string | null>(null);
  schema = $state<DatabaseSchema | null>(null);
  /** Connecting or loading the schema. */
  loading = $state(false);
  /** Why connect or schema failed. */
  error = $state<string | null>(null);
  sql = $state('');
  result = $state<DatabaseQueryResult | null>(null);
  running = $state(false);
  queryError = $state<string | null>(null);

  readonly #client: DatabaseClient;
  #disposed = false;
  #connecting: Promise<string> | null = null;

  constructor(path: string, sessionManagerId: string | null, client?: DatabaseClient) {
    this.path = path;
    this.sessionManagerId = sessionManagerId;
    this.#client = client ?? createDatabaseClient(sessionManagerId);
  }

  get disposed(): boolean {
    return this.#disposed;
  }

  /** Connect, then load the schema. Safe to call again as a retry. */
  async open(): Promise<void> {
    if (this.#disposed) return;
    this.loading = true;
    this.error = null;
    try {
      const schema = await this.#withConnection((id) => this.#client.schema(id));
      if (!this.#disposed) this.schema = schema;
    } catch (error) {
      if (!this.#disposed) this.error = describe(error);
    } finally {
      this.loading = false;
      flushSync();
    }
  }

  /** Run `sql` (default: the editor's text). Ignored while a query is running. */
  async run(sql: string = this.sql): Promise<void> {
    const text = sql.trim();
    if (this.#disposed || this.running || !text) return;
    this.sql = sql;
    this.running = true;
    this.queryError = null;
    try {
      const result = await this.#withConnection((id) => this.#client.query(id, text));
      if (!this.#disposed) this.result = result;
    } catch (error) {
      if (!this.#disposed) {
        this.result = null;
        this.queryError = describe(error);
      }
    } finally {
      this.running = false;
      flushSync();
    }
  }

  /** A click on a table or view in the schema: show its first rows. */
  selectTable(name: string): Promise<void> {
    return this.run(selectAllSql(name));
  }

  /** Close the daemon's connection. Idempotent; a connect still in flight is closed on arrival. */
  dispose(): void {
    if (this.#disposed) return;
    this.#disposed = true;
    const id = this.connectionId;
    this.connectionId = null;
    if (id) void this.#client.close(id).catch(() => { /* the idle sweep reclaims it */ });
  }

  #connect(): Promise<string> {
    this.#connecting ??= this.#client.connect(this.path)
      .then((id) => {
        if (this.#disposed) {
          void this.#client.close(id).catch(() => {});
          throw new DatabaseError('aborted', 'The database browser was closed.');
        }
        this.connectionId = id;
        return id;
      })
      .finally(() => {
        this.#connecting = null;
      });
    return this.#connecting;
  }

  async #withConnection<T>(operation: (connectionId: string) => Promise<T>): Promise<T> {
    const first = this.connectionId ?? await this.#connect();
    try {
      return await operation(first);
    } catch (error) {
      if (this.#disposed || !(error instanceof DatabaseError) || !error.connectionLost) throw error;
      // Another request may already have reconnected; reuse that rather than open a second.
      if (this.connectionId === first) this.connectionId = null;
      return operation(this.connectionId ?? await this.#connect());
    }
  }
}

function describe(error: unknown): string {
  if (error instanceof Error && error.message) return error.message;
  return 'Database request failed';
}
