# Current-source security verification

Run the focused Git and process-runner security suite from the repository root:

```powershell
pwsh -NoProfile -File scripts/verify-current-source-security.ps1
```

The script restores with `--locked-mode` into a fresh temporary NuGet package
directory, so it verifies the committed package hashes without reading from or
mutating the global package cache. It also redirects all build intermediates and
outputs outside the checkout through `IsolatedBuildRoot`; a running BeagleTerm
process therefore cannot lock the assemblies used by this verification run.

The focused filter executes `GitRpcHandlerTests`, `GitProxyTests`,
`GitServiceTests`, `ProcessRunnerSecurityTests`, `GitWorktreeRpcTests`, and
`GitFunctionIntegrationTests` against current source. The temporary package and
build directory is removed when the run finishes.
