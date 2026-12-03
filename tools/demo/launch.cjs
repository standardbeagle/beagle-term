// Entry point for the demo runner: `node tools/demo/launch.cjs [args]`.
//
// The runner and its scenarios are TypeScript and import the Playwright fixtures under
// tests/playwright/fixtures directly (CommonJS-style TS: extensionless imports, `require`,
// `__dirname`). Node's own type stripping cannot load those, and this tool must not bring a
// second toolchain, so this file does the two things needed to run them as they are:
//
//   1. resolves packages from tests/playwright/node_modules (the one Playwright install), and
//   2. registers a `.ts` loader built on the `typescript` package that install already has
//      (`transpileModule` — transpile only, no type check; run `tsrs -p tools/demo` for that).
'use strict';

const fs = require('node:fs');
const path = require('node:path');
const Module = require('node:module');

const repoRoot = path.resolve(__dirname, '..', '..');
const playwrightDir = path.join(repoRoot, 'tests', 'playwright');
const nodeModules = path.join(playwrightDir, 'node_modules');

if (!fs.existsSync(path.join(nodeModules, '@playwright', 'test'))) {
  console.error(
    `[demo] ${nodeModules} has no @playwright/test.\n` +
      '       Install the E2E dependencies first:  pnpm --dir tests/playwright install'
  );
  process.exit(2);
}

// Make `require('@playwright/test')`, `require('ws')` etc. resolve from tools/demo too.
const existing = process.env.NODE_PATH ? process.env.NODE_PATH.split(path.delimiter) : [];
if (!existing.includes(nodeModules)) {
  process.env.NODE_PATH = [nodeModules, ...existing].join(path.delimiter);
  Module.Module._initPaths();
}

const ts = require(path.join(nodeModules, 'typescript'));

const compilerOptions = {
  module: ts.ModuleKind.CommonJS,
  target: ts.ScriptTarget.ES2022,
  esModuleInterop: true,
  allowSyntheticDefaultImports: true,
  inlineSourceMap: true,
  inlineSources: true,
};

// Replaces Node's built-in `.ts` handler (type stripping), which would treat these files as ESM.
require.extensions['.ts'] = function loadTypeScript(module, filename) {
  const source = fs.readFileSync(filename, 'utf8');
  const { outputText } = ts.transpileModule(source, { compilerOptions, fileName: filename });
  module._compile(outputText, filename);
};

if (typeof process.setSourceMapsEnabled === 'function') process.setSourceMapsEnabled(true);

process.env.BEAGLE_DEMO_REPO_ROOT = repoRoot;

require('./run.ts')
  .main(process.argv.slice(2))
  .then((code) => {
    process.exitCode = code;
  })
  .catch((err) => {
    console.error('[demo] runner crashed:', err && err.stack ? err.stack : err);
    process.exitCode = 3;
  });
