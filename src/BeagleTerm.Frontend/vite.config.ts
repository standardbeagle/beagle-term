import { defineConfig } from 'vitest/config';
import type { Plugin } from 'vite';
import { svelte } from '@sveltejs/vite-plugin-svelte';
import { resolve } from 'path';
import { TEST_TIMEOUT_MS } from './src/test-setup/test-timeouts';
import { vitestMaxWorkers } from './src/test-setup/vitest-workers';
import { availableParallelism } from 'os';
import { readChangelog } from './src/changelog-build/changelog-gen';
import { framePagePlugin } from './src/dev-server/frame-page';
import { loadGuardPlugin } from './src/dev-server/load-guard-page';
import { createDevTokenReader, devPagePorts, devPagePortsPlugin, devTokenFile, devTokenProxy, DEV_PAGE_PORT } from './src/dev-server/dev-token';

const backendPort = process.env.BACKEND_PORT ?? '5280';
const backendHttpTarget = `http://127.0.0.1:${backendPort}`;
const backendWsTarget = `ws://127.0.0.1:${backendPort}`;
// The backend's per-launch token, added to what the proxy forwards FROM THE DEV PAGE only (isDevPageRequest in
// src/dev-server/dev-token.ts): a request with no Origin or a foreign one is forwarded without it. Never logged.
const pagePorts = devPagePorts(process.env, DEV_PAGE_PORT);
const forwardWithToken = devTokenProxy(
  createDevTokenReader(devTokenFile(backendPort, process.env, resolve(__dirname, '../..'))),
  pagePorts
);

/**
 * What the production bundle is minified for. The page only ever runs in WebView2 (evergreen
 * Chromium) and Playwright's Chromium, so nothing older is owed. It must NOT be Vite's default
 * es2020-era baseline: that lowers `||=`, and esbuild's minifier, lowering xterm 6.0.0's
 * `let r; (P => …)(r ||= {})` in `requestMode`, drops the declaration and keeps the assignment to an
 * undeclared name. Every DECRQM query (`ESC[?2026$p` — agy asks it at startup) then threw
 * ReferenceError inside xterm's parse, and a throw there wedges the terminal's write queue for good:
 * nothing after the query was ever drawn, not even a repaint. The dev server does not minify, so no
 * E2E could see it. `xterm-bundle.test.ts` minifies xterm with this target and sends it a DECRQM.
 */
export const BUILD_TARGET = 'es2022';

/**
 * The phone's page is `mobile.html` (a second entry, so the desktop's main chunk does not carry it), and it
 * lives at `/m/` (docs/design/web-client/DESIGN.md, "Mobile UI"). The web host maps the path itself
 * (W3-contract.md §1); this does the same for the dev and preview servers, which serve `mobile.html` by name.
 */
export function mobileRoute(url: string | undefined): string | undefined {
  if (!url) return url;
  const m = /^\/m\/?(?=$|[?#])(.*)$/.exec(url);
  return m ? `/mobile.html${m[1]}` : url;
}

/** Where the phone's service worker is written, relative to the build's root: served at `/m/sw.js`, scope `/m/`. */
export const SERVICE_WORKER_FILE = 'm/sw.js';

/**
 * The service worker is registered as a classic script (iOS Safari's support for module workers is not one to lean
 * on), so its chunk must be self-contained: an `import` in it would be a syntax error and push would silently stop.
 * Fails the build if Rollup split anything out of it.
 */
function serviceWorkerChunkPlugin(): Plugin {
  return {
    name: 'beagle-service-worker-chunk',
    apply: 'build',
    generateBundle(_options, bundle) {
      const sw = bundle[SERVICE_WORKER_FILE];
      if (!sw) return;
      if (sw.type !== 'chunk' || sw.imports.length > 0 || sw.dynamicImports.length > 0 || /^\s*(import|export)\b/m.test(sw.code)) {
        this.error(`${SERVICE_WORKER_FILE} must be one self-contained script; it imports ${sw.type === 'chunk' ? sw.imports.join(', ') : '?'}`);
      }
    }
  };
}

/** Where the phone's "What's new" list is written, relative to the build's root (`src/mobile/changelog.ts`). */
export const CHANGELOG_FILE = 'changelog.json';

/**
 * The checkout's history as the phone's "What's new" list (`src/changelog-build/changelog-gen.ts`), read once per build: written
 * beside the pages at build, served live by the dev server. Every build path (`tman build`, `scripts/build.sh`,
 * `publish-windows.ps1`, `tman push-win`) runs `vite build`, so every package carries it.
 */
const changelog = readChangelog(__dirname);

function changelogPlugin(): Plugin {
  const body = () => JSON.stringify(changelog);
  return {
    name: 'beagle-changelog',
    generateBundle() {
      this.emitFile({ type: 'asset', fileName: CHANGELOG_FILE, source: body() });
    },
    configureServer(server) {
      server.middlewares.use((req, res, next) => {
        if (req.url?.split('?')[0] !== `/${CHANGELOG_FILE}`) return next();
        res.setHeader('Content-Type', 'application/json');
        res.setHeader('Cache-Control', 'no-store');
        res.end(body());
      });
    }
  };
}

function mobileRoutePlugin(): Plugin {
  const rewrite = (req: { url?: string }, _res: unknown, next: () => void) => {
    req.url = mobileRoute(req.url);
    next();
  };
  return {
    name: 'beagle-mobile-route',
    configureServer(server) {
      server.middlewares.use(rewrite);
    },
    configurePreviewServer(server) {
      server.middlewares.use(rewrite);
    }
  };
}

export default defineConfig({
  plugins: [svelte(), devPagePortsPlugin(pagePorts), mobileRoutePlugin(), framePagePlugin(resolve(__dirname, 'public/frame.html')), loadGuardPlugin(resolve(__dirname, 'public/load-guard.js')), serviceWorkerChunkPlugin(), changelogPlugin()],
  // The commit this bundle was built from: the phone's "What's new" starts from the one it last ran.
  define: { __BEAGLE_COMMIT__: JSON.stringify(changelog.head ?? '') },
  base: './',
  // A parallel E2E run starts one dev server per lane from this directory
  // (scripts/start-frontend.ps1). Each gets its own dependency-optimizer cache, so two servers
  // never rewrite node_modules/.vite under each other. Unset: Vite's default.
  ...(process.env.BEAGLE_VITE_CACHE_DIR ? { cacheDir: process.env.BEAGLE_VITE_CACHE_DIR } : {}),
  build: {
    target: BUILD_TARGET,
    outDir: '../BeagleTerm/wwwroot',
    // Keep prior content-hashed assets available while concurrent MSBuild project-reference
    // passes finish copying the filenames they enumerated before this rebuild. Vite overwrites
    // index.html and emits new hashes, so stale chunks are unreachable but cannot disappear
    // mid-copy and trigger MSB3030 on the first dotnet build after a frontend edit.
    emptyOutDir: false,
    sourcemap: true,
    rollupOptions: {
      input: {
        main: resolve(__dirname, 'index.html'),
        // The phone (src/mobile): its own entry, so nothing it needs grows the window's startup chunk.
        mobile: resolve(__dirname, 'mobile.html'),
        // The web host's pairing page (docs/design/web-client/W3-contract.md §1): its own entry, so the
        // desktop bundle never loads on a phone.
        pair: resolve(__dirname, 'pair.html'),
        // The phone's service worker (W6): served at /m/sw.js so its scope is /m/, under a fixed name (a worker
        // URL must not change between builds), as one classic script (serviceWorkerChunkPlugin checks).
        sw: resolve(__dirname, 'src/mobile/sw.ts')
      },
      output: {
        entryFileNames: (chunk) => (chunk.name === 'sw' ? SERVICE_WORKER_FILE : 'assets/[name]-[hash].js')
      },
      onwarn(warning, defaultHandler) {
        // Svelte compiler emits @__PURE__ in positions Rollup can't use — harmless
        if (warning.code === 'SOURCEMAP_ERROR' || warning.message?.includes('@__PURE__')) return;
        defaultHandler(warning);
      }
    }
  },
  server: {
    port: DEV_PAGE_PORT,
    strictPort: true,
    proxy: {
      '/ws': {
        target: backendWsTarget,
        ws: true,
        changeOrigin: true,
        rewrite: (path) => path.replace(/^\/ws/, ''),
        configure: forwardWithToken
      },
      '/session-file': {
        target: backendHttpTarget,
        changeOrigin: true,
        configure: forwardWithToken
      },
      '/plugins': {
        target: backendHttpTarget,
        changeOrigin: true,
        configure: forwardWithToken
      }
    }
  },
  resolve: {
    alias: {
      '$lib': resolve(__dirname, 'src/lib')
    }
  },
  test: {
    environment: 'node',
    // A component compiled for the page imports this to set up Svelte's access to the DOM (since 5.60). Under the
    // tests' resolve conditions the package answers with its server file, which does nothing, and every mount fails.
    alias: {
      'svelte/internal/init-operations': resolve(__dirname, 'node_modules/svelte/src/internal/init-operations.js')
    },
    include: ['src/**/*.test.ts'],
    // Each file waits for the lazy imports it started (lazyModule): see the file for the ~55s it took off every run.
    // hang-bound-waits: vi.waitFor / vi.waitUntil wait for an OUTCOME, so they default to the shared
    // hang bound (src/test-setup/test-timeouts.ts) instead of vitest's 1s.
    setupFiles: ['src/test-setup/settle-lazy-loads.ts', 'src/test-setup/hang-bound-waits.ts', 'src/test-setup/cancelled-animations.ts'],
    // vitest's defaults (5s per test, 10s per hook) are wall-clock limits that failed tests on a
    // loaded runner for being slow, not wrong. A test fails on its outcome; these only stop a test
    // that will never finish, and sit above HANG_MS so the wait inside names the failure first.
    // Durations worth watching are budgets that report (src/test-setup/perf-budget.ts).
    testTimeout: TEST_TIMEOUT_MS,
    hookTimeout: TEST_TIMEOUT_MS,
    // vmThreads, not threads: each file still gets its own module graph and globals (a VM
    // context per file — no shared store singletons, which is why `isolate: false` is not an
    // option here), but the worker and its environment are reused instead of rebuilt per file.
    // Measured on this suite (8 logical CPUs): `tman vitest` wall 25.8s -> 17.2s, the difference
    // being environment setup (happy-dom) and worker preparation. The cost is memory: a VM
    // context's modules are only reclaimed when its worker is recycled past memoryLimit, so the
    // run peaks at ~2.0GB against threads' ~1.1GB. Four workers rather than the default seven
    // (2.6GB peak, ~2s faster) because this machine runs builds beside it. Fewer when a fleet runner
    // booked fewer cores for the run (FLEET_RUN_CORES), or the cgroup's CPU quota allows fewer
    // (vitest-workers.ts). A file's vi.mock must not leak to the next file in its worker, which
    // vitest 4's vmThreads did (src/test-setup/vm-isolation.test.ts, fixed in vitest 5).
    // (Vitest 4 moved these out of `poolOptions.vmThreads`: `memoryLimit` is `vmMemoryLimit`,
    // `maxThreads` is `maxWorkers`.)
    // 200 MB, not 300: the whole suite's peak fell 2589/2011 -> 1786/1720 MB (Linux, 6 cores, two
    // rounds). It always ran last in its round, so its shorter wall time proves nothing.
    pool: 'vmThreads',
    vmMemoryLimit: '200MB',
    maxWorkers: vitestMaxWorkers(process.env.FLEET_RUN_CORES, availableParallelism()),
    // A test's console output goes straight to the worker's stdout, not over its RPC to the main
    // process. A worker recycled past vmMemoryLimit while a log was still in flight failed the
    // whole run with `EnvironmentTeardownError: Closing rpc while "onUserConsoleLog" was pending`
    // and every test green (four PRs on 2026-12-13; "originated in" named whichever file ran next).
    // The cost: a line is no longer labelled with the test that printed it.
    disableConsoleIntercept: true,
  }
});
