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
    pool: 'threads',
  }
});
