import { defineConfig } from 'vitest/config';
import { svelte } from '@sveltejs/vite-plugin-svelte';
import { resolve } from 'path';

const backendPort = process.env.BACKEND_PORT ?? '5280';
const backendHttpTarget = `http://127.0.0.1:${backendPort}`;
const backendWsTarget = `ws://127.0.0.1:${backendPort}`;

export default defineConfig({
  plugins: [svelte()],
  base: './',
  build: {
    outDir: '../BeagleTerm/wwwroot',
    // Keep prior content-hashed assets available while concurrent MSBuild project-reference
    // passes finish copying the filenames they enumerated before this rebuild. Vite overwrites
    // index.html and emits new hashes, so stale chunks are unreachable but cannot disappear
    // mid-copy and trigger MSB3030 on the first dotnet build after a frontend edit.
    emptyOutDir: false,
    sourcemap: true,
    rollupOptions: {
      input: {
        main: resolve(__dirname, 'index.html')
      },
      onwarn(warning, defaultHandler) {
        // Svelte compiler emits @__PURE__ in positions Rollup can't use — harmless
        if (warning.code === 'SOURCEMAP_ERROR' || warning.message?.includes('@__PURE__')) return;
        defaultHandler(warning);
      }
    }
  },
  server: {
    port: 5273,
    strictPort: true,
    proxy: {
      '/ws': {
        target: backendWsTarget,
        ws: true,
        changeOrigin: true,
        rewrite: (path) => path.replace(/^\/ws/, '')
      },
      '/session-file': {
        target: backendHttpTarget,
        changeOrigin: true
      },
      '/plugins': {
        target: backendHttpTarget,
        changeOrigin: true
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
    include: ['src/**/*.test.ts'],
    // vmThreads, not threads: each file still gets its own module graph and globals (a VM
    // context per file — no shared store singletons, which is why `isolate: false` is not an
    // option here), but the worker and its environment are reused instead of rebuilt per file.
    // Measured on this suite (8 logical CPUs): `tman vitest` wall 25.8s -> 17.2s, the difference
    // being environment setup (happy-dom) and worker preparation. The cost is memory: a VM
    // context's modules are only reclaimed when its worker is recycled past memoryLimit, so the
    // run peaks at ~2.0GB against threads' ~1.1GB. Four workers rather than the default seven
    // (2.6GB peak, ~2s faster) because this machine runs builds beside it.
    pool: 'vmThreads',
    poolOptions: { vmThreads: { memoryLimit: '300MB', maxThreads: 4 } },
  }
});
