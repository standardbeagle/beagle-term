/**
 * Where the E2E backend's session server lives on a WSL distro or SSH fixture host.
 *
 * Remote daemons are scoped by INSTANCE (src/BeagleTerm/Pty/Transport/RemoteHostLayout.cs): the
 * default instance — the installed app — keeps ~/.beagle-term, and a named one deploys into
 * ~/.beagle-term-<name>, binds its socket under beagle-term-<name>, and takes
 * ~/.beagle-term-<name>.deploy.lock. Every E2E backend runs as `e2e` (start-backend.ps1
 * -IsolatedRuntime, which `backend-e2e` passes; playwright.config.ts for the backend it starts),
 * so a spec that reads a version marker or resets a daemon on a host must use these paths — the
 * default ones belong to whatever else uses that host, and the backend never looks there.
 *
 * With more than one lane (fixtures/lanes.ts) each worker's backend is its own instance, `e2e-wN`;
 * playwright.config.ts puts the worker's in BEAGLE_E2E_INSTANCE before any spec loads. Read from
 * there and never from BEAGLETERM_INSTANCE, which a run launched from inside a BeagleTerm terminal
 * inherits from that terminal's daemon (`dev`, `default`) and which names no E2E backend.
 */
export const E2E_INSTANCE = process.env.BEAGLE_E2E_INSTANCE?.trim() || 'e2e';

/** The install directory under the remote user's home, without `~/`. */
export const REMOTE_SERVER_DIR = `.beagle-term-${E2E_INSTANCE}`;

/** Suffix of the remote socket directory: `$XDG_RUNTIME_DIR/beagle-term-e2e`, `/tmp/beagle-term-<user>-e2e`. */
export const REMOTE_SOCKET_SUFFIX = `-${E2E_INSTANCE}`;

/** The SSH fixtures' test user's install directory. */
export const FIXTURE_SERVER_DIR = `/home/testuser/${REMOTE_SERVER_DIR}`;

/**
 * The E2E daemon's own log on a host, relative to the remote home: inside the instance's install
 * directory (RemoteHostLayout.ServerLogPath), never the default instance's ~/.beagle-term.
 */
export const REMOTE_SERVER_LOG = `${REMOTE_SERVER_DIR}/server.log`;

/** The SSH fixtures' test user's E2E daemon log. */
export const FIXTURE_SERVER_LOG = `/home/testuser/${REMOTE_SERVER_LOG}`;
