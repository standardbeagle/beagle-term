import { spawnSync } from 'node:child_process';
import { existsSync } from 'node:fs';
import { homedir } from 'node:os';
import { resolve, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

// The backend and local session server a CI-style run starts (playwright.config.ts webServer), built into
// BEAGLE_PLAYWRIGHT_BUILD_ROOT. One copy of where and how, for the workflow's build step (build-backend.mjs) and for the start
// (start-backend.mjs), so that what is started is what was built.
const buildRoot = process.env.BEAGLE_PLAYWRIGHT_BUILD_ROOT;
if (!buildRoot) throw new Error('BEAGLE_PLAYWRIGHT_BUILD_ROOT is required');

const src = fileURLToPath(new URL('../../../src', import.meta.url));
const sessionServerProject = resolve(src, 'BeagleTerm.SessionServer', 'BeagleTerm.SessionServer.csproj');
const appProject = resolve(src, 'BeagleTerm', 'BeagleTerm.csproj');
const sessionServerOutput = `${resolve(buildRoot, 'BeagleTerm.SessionServer', 'bin')}${sep}`;
const appDll = resolve(buildRoot, 'bin', 'BeagleTerm', 'Debug', 'net10.0', 'BeagleTerm.dll');
export const sessionServerDll = resolve(sessionServerOutput, 'Debug', 'net10.0', 'BeagleTerm.SessionServer.dll');

const properties = [
  `-p:IsolatedBuildRoot=${buildRoot}`,
  '-p:SkipSessionServer=true',
  '-p:SkipFrontend=true',
  '-p:RestoreLockedMode=true',
];
// The same rule as fixtures/build-layout.ts `packages`: the caller's NuGet folder, else NuGet's default.
const environment = {
  ...process.env,
  NUGET_PACKAGES: process.env.NUGET_PACKAGES?.trim() || resolve(homedir(), '.nuget', 'packages'),
  DOTNET_CLI_USE_MSBUILD_SERVER: '0',
};

/** Builds both; ends this process with dotnet's exit code when one fails. */
export function buildBackend() {
  for (const [project, output] of [
    [sessionServerProject, [`-p:BaseOutputPath=${sessionServerOutput}`]],
    [appProject, []],
  ]) {
    const started = Date.now();
    console.log(`[build-backend] ${project}`);
    const build = spawnSync(
      'dotnet',
      ['build', project, '-c', 'Debug', ...properties, ...output, '--disable-build-servers', '--nologo', '-v:m'],
      { stdio: 'inherit', env: environment }
    );
    if (build.error) throw build.error;
    if (build.status !== 0) process.exit(build.status ?? 1);
    console.log(`[build-backend] built in ${Math.round((Date.now() - started) / 1000)}s`);
  }
}

/** What is missing of a finished build, or null. */
export function missingBuild() {
  return [sessionServerDll, appDll].find((file) => !existsSync(file)) ?? null;
}

/** `dotnet` arguments that start the built backend. */
export function runArguments(port) {
  return ['run', '--no-build', '--project', appProject, '-c', 'Debug', ...properties, '--', '--dev-server', '--port', port];
}
