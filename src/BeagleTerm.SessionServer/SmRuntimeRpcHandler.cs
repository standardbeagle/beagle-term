using BeagleTerm.Pty.Transport;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The session manager's own runtime state, asked for over RPC: its background jobs, its variables
/// and widget registry, whether it is running something, and its PowerShell modules.
///
/// <para>
/// All of it lived in the GUI process, against the GUI's own companion runspace and
/// <c>JobManager</c>, while the commands the user actually typed ran here. So a job the daemon
/// announced could not be listed, read, stopped or removed; a module imported from the panel went
/// into a runspace no terminal used; and <c>bt var</c> could not see what <c>bt exec</c> had set.
/// Every method here is addressed by the SESSION MANAGER's id (<c>sessionManagerId</c>, with
/// <c>sessionId</c> accepted for the historical spelling) and answers from that manager alone —
/// an unknown id is an error, never a different manager's state.
/// </para>
/// <para>
/// Ordering: every method starts with <c>sm.</c>, so <see cref="DispatchOrdering"/> chains it
/// with that manager's other requests. Anything that touches the runspace takes its exec gate
/// (<see cref="SessionManagerInstance.RunInternalAsync"/> / <c>WithRunspace</c>).
/// </para>
/// </summary>
internal sealed partial class SmRuntimeRpcHandler : RpcHandlerBase
{
    /// <summary>
    /// How long a module operation waits for a running command to release the runspace. Longer than
    /// a completion's 2s — a module list is a deliberate click, not a keystroke — but bounded: the
    /// answer to "busy" is a message, not a request that queues behind a long build.
    /// </summary>
    private static readonly TimeSpan ModuleWait = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, SessionManagerInstance> _sessionManagers;

    private readonly ModulePackageUploads _uploads;

    /// <summary>Where packages are received and installed; a test names its own.</summary>
    internal Func<string> ModulesFolder { get; set; } = SmModuleScripts.UserModulesPath;

    /// <summary>Packages on their way in, of every client.</summary>
    internal int UploadCount => _uploads.Count;

    public SmRuntimeRpcHandler(ConcurrentDictionary<string, SessionManagerInstance> sessionManagers)
    {
        _uploads = new ModulePackageUploads(() => ModulesFolder());
        _sessionManagers = sessionManagers;

        Register("sm.jobs.list", RpcWork.Plumbing, HandleJobsList);
        Register("sm.jobs.output", RpcWork.Plumbing, HandleJobsOutput);
        Register("sm.jobs.stop", RpcWork.Plumbing, HandleJobsStop);
        Register("sm.jobs.seen", RpcWork.Plumbing, HandleJobsSeen);
        Register("sm.jobs.remove", RpcWork.Plumbing, HandleJobsRemove);
        Register("sm.variable.get", RpcWork.Plumbing, HandleVariableGet);
        Register("sm.widget.get", RpcWork.Plumbing, HandleWidgetGet);
        Register("sm.status", RpcWork.Plumbing, HandleStatus);
        Register("sm.modules.list", RpcWork.Plumbing, HandleModulesList);
        Register("sm.modules.installed", RpcWork.Plumbing, HandleModulesInstalled);
        Register("sm.modules.import", RpcWork.Plumbing, HandleModulesImport);
        Register("sm.modules.remove", RpcWork.Plumbing, HandleModulesRemove);
        Register("sm.modules.addPath", RpcWork.Plumbing, HandleModulesAddPath);
        Register("sm.modules.install", RpcWork.Plumbing, HandleModulesInstall);
        Register("sm.modules.upload", RpcWork.Plumbing, HandleModulesUpload);
        Register("sm.modules.dropUpload", RpcWork.Plumbing, HandleModulesDropUpload);
        RegisterGrid();
        RegisterForms();
    }

    /// <summary>Whether <paramref name="method"/> belongs to this handler (routed before the generic <c>sm.</c> case).</summary>
    public static bool Handles(string method) =>
        method.StartsWith("sm.jobs.", StringComparison.Ordinal)
        || method.StartsWith("sm.modules.", StringComparison.Ordinal)
        || method.StartsWith("sm.grid.", StringComparison.Ordinal)
        || method.StartsWith("sm.form.", StringComparison.Ordinal)
        || method is "sm.variable.get" or "sm.widget.get" or "sm.status";

    // ---- jobs ----------------------------------------------------------------------------

    private static object JobInfo(BeagleJob job) => new
    {
        id = job.Id,
        instanceId = job.InstanceId.ToString(),
        name = job.Name,
        state = job.State.ToString(),
        hasMoreData = job.HasMoreData,
        command = Secrets.SecretText.RedactOrNull(job.Command),
        startTime = job.StartTime,
        endTime = job.EndTime,
        seen = job.Seen
    };

    private static object JobInfo(RunspaceHost.JobSnapshot job) => new
    {
        id = job.Id,
        instanceId = job.InstanceId.ToString(),
        name = job.Name,
        state = job.State,
        hasMoreData = job.HasMoreData,
        command = Secrets.SecretText.RedactOrNull(job.Command),
        startTime = job.StartTime,
        endTime = job.EndTime,
        seen = job.Seen
    };

    /// <summary>
    /// The job a request names, as the runspace host is asked for it: by <c>instanceId</c>, else <c>id</c>.
    /// False when the request names none, or an <c>instanceId</c> that is not one.
    /// </summary>
    private static bool HostedJobRef(JsonRpcRequest request, out Guid? instanceId, out int? id)
    {
        instanceId = null;
        id = null;
        if (request.GetStringParam("instanceId") is { } instance)
        {
            if (!Guid.TryParse(instance, out var guid)) return false;
            instanceId = guid;
            return true;
        }
        id = GetIntParam(request, "id");
        return id is not null;
    }

    private Task HandleJobsList(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async sm =>
        {
            if (sm.Hosted is { } hosted)
            {
                await client.WriteResponseAsync(request.Id, new { jobs = hosted.ListJobs().Select(JobInfo).ToList() }, ct);
                return;
            }
            var jobs = sm.JobManager.GetJobs().Select(JobInfo).ToList();
            await client.WriteResponseAsync(request.Id, new { jobs }, ct);
        });

    private Task HandleJobsOutput(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async sm =>
        {
            if (sm.Hosted is { } hosted)
            {
                var read = HostedJobRef(request, out var hostedInstance, out var hostedId)
                    ? hosted.ReadJobOutput(hostedInstance, hostedId, ReadCursor(request.GetParam("after")),
                        request.GetParam("keep") is { ValueKind: JsonValueKind.True })
                    : null;
                if (read is not { } r)
                {
                    await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Job not found", ct);
                    return;
                }
                var o = r.Output;
                await client.WriteResponseAsync(request.Id, new
                {
                    instanceId = r.Job.InstanceId.ToString(),
                    output = o.Output.Select(item => Secrets.SecretText.RedactValue(ProjectOutputItem(item))).ToList(),
                    errors = Secrets.SecretText.Redact(o.Errors),
                    warnings = Secrets.SecretText.Redact(o.Warnings),
                    hasMoreData = o.HasMoreData,
                    droppedCount = o.DroppedCount,
                    next = o.Next is { } n ? new { output = n.Output, errors = n.Errors, warnings = n.Warnings } : null,
                    droppedTotal = o.Next is null ? (int?)null : o.DroppedCount
                }, ct);
                return;
            }
            var jobs = sm.JobManager;
            var job = FindJob(jobs, request);
            if (job is null)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Job not found", ct);
                return;
            }

            // `after` makes this a cursor read: only what is new to that reader, nothing consumed.
            // Without it the historical semantics hold (`keep` peeks at everything, else consume).
            var after = ReadCursor(request.GetParam("after"));
            var keep = request.GetParam("keep") is { ValueKind: JsonValueKind.True };
            var output = after is { } cursor ? jobs.ReceiveJobAfter(job.Id, cursor) : jobs.ReceiveJob(job.Id, keep);
            if (output is null)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Job not found", ct);
                return;
            }

            await client.WriteResponseAsync(request.Id, new
            {
                instanceId = job.InstanceId.ToString(),
                // A job's output items are arbitrary .NET objects (FileInfo, Process, ...).
                // Reflecting those onto the wire is unbounded; project them to what the job list
                // can show.
                // Redacted like the command bar's own streams (SPEC §7.1): a job is a command too.
                output = output.Output.Select(o => Secrets.SecretText.RedactValue(ProjectOutputItem(o))).ToList(),
                errors = Secrets.SecretText.Redact(output.Errors),
                warnings = Secrets.SecretText.Redact(output.Warnings),
                hasMoreData = output.HasMoreData,
                // Non-zero => this is the retained head, not the whole job output.
                droppedCount = output.DroppedCount,
                // Cursor reads only: where the next read starts, and the job's TOTAL loss (a
                // figure to replace, where droppedCount on a consuming read is one to add).
                next = output.Next is { } next
                    ? new { output = next.Output, errors = next.Errors, warnings = next.Warnings }
                    : null,
                droppedTotal = output.Next is null ? (int?)null : output.DroppedCount
            }, ct);
        });

    /// <summary>An <c>after</c> cursor off the wire; missing or negative fields read as 0.</summary>
    internal static JobOutputCursor? ReadCursor(JsonElement? element)
    {
        if (element is not { ValueKind: JsonValueKind.Object } cursor) return null;
        static int Field(JsonElement cursor, string name) =>
            cursor.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number
            && el.TryGetInt32(out var value) && value > 0 ? value : 0;
        return new JobOutputCursor(Field(cursor, "output"), Field(cursor, "errors"), Field(cursor, "warnings"));
    }

    private Task HandleJobsStop(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async sm =>
        {
            if (sm.Hosted is { } hosted)
            {
                var stopped = HostedJobRef(request, out var hostedInstance, out var hostedId) ? hosted.StopJob(hostedInstance, hostedId) : null;
                if (stopped is not { } st)
                    await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Job not found", ct);
                else
                    await client.WriteResponseAsync(request.Id, new { instanceId = st.InstanceId, success = st.Success }, ct);
                return;
            }
            var job = FindJob(sm.JobManager, request);
            if (job is null)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Job not found", ct);
                return;
            }

            var success = sm.JobManager.StopJob(job.Id);
            await client.WriteResponseAsync(request.Id,
                new { instanceId = job.InstanceId.ToString(), success }, ct);
        });

    /// <summary>The user has seen how the job ended. Kept with the job, and told to every client that lists it.</summary>
    private Task HandleJobsSeen(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async sm =>
        {
            (string InstanceId, bool Success)? marked = null;
            if (sm.Hosted is { } hosted)
            {
                if (HostedJobRef(request, out var hostedInstance, out var hostedId)) marked = hosted.MarkJobSeen(hostedInstance, hostedId);
            }
            else if (FindJob(sm.JobManager, request) is { } job)
            {
                job.MarkSeen();
                marked = (job.InstanceId.ToString(), job.Seen);
            }
            if (marked is not { } m)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Job not found", ct);
                return;
            }

            await client.WriteResponseAsync(request.Id, new { instanceId = m.InstanceId, success = m.Success }, ct);
            if (m.Success)
                _ = sm.SendNotificationAsync(JsonRpcProtocol.SerializeNotification("job.seen", new { sessionId = sm.Id, instanceId = m.InstanceId }));
        });

    private Task HandleJobsRemove(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async sm =>
        {
            if (sm.Hosted is { } hosted)
            {
                var removed = HostedJobRef(request, out var hostedInstance, out var hostedId)
                    ? hosted.RemoveJob(hostedInstance, hostedId, request.GetParam("force") is { ValueKind: JsonValueKind.True })
                    : null;
                if (removed is not { } rm)
                    await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Job not found", ct);
                else
                    await client.WriteResponseAsync(request.Id, new { instanceId = rm.InstanceId, success = rm.Success }, ct);
                return;
            }
            var job = FindJob(sm.JobManager, request);
            if (job is null)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Job not found", ct);
                return;
            }

            var instanceId = job.InstanceId.ToString();
            var force = request.GetParam("force") is { ValueKind: JsonValueKind.True };
            var success = sm.JobManager.RemoveJob(job.Id, force);
            await client.WriteResponseAsync(request.Id, new { instanceId, success }, ct);
        });

    /// <summary>A job by <c>instanceId</c> (preferred: stable across a list reload) or numeric <c>id</c>.</summary>
    private static BeagleJob? FindJob(BeagleJobManager jobs, JsonRpcRequest request)
    {
        if (request.GetStringParam("instanceId") is { } instance)
            return Guid.TryParse(instance, out var guid) ? jobs.GetJobByInstanceId(guid) : null;

        var id = GetIntParam(request, "id");
        return id is { } numeric ? jobs.GetJob(numeric) : null;
    }

    internal static object ProjectOutputItem(object? item) => item switch
    {
        null => "",
        string or bool or byte or short or int or long or float or double or decimal => item,
        _ => item.ToString() ?? ""
    };

    // ---- variables, widgets, status ---------------------------------------------------------

    private Task HandleVariableGet(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async sm =>
        {
            var name = request.GetStringParam("name");
            if (string.IsNullOrEmpty(name))
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'name' parameter", ct);
                return;
            }

            var value = sm.GetVariableValue(name);
            await client.WriteResponseAsync(request.Id,
                // `$k = Get-BeagleSecret K -AsPlainText` must not hand the value to `bt var` / an agent.
                new { name, found = value is not null, value = value is null ? null : Secrets.SecretText.RedactValue(ProjectVariable(value)) }, ct);
        });

    /// <summary>Scalars stay scalars (<c>bt var</c> prints them as such); anything else is its string form.</summary>
    internal static object ProjectVariable(object value)
    {
        if (value is System.Management.Automation.PSObject pso && pso.BaseObject is { } inner)
            value = inner;
        return value switch
        {
            string or bool or int or long or double or float or decimal => value,
            ObjectData or ObjectData[] => value,
            _ => value.ToString() ?? ""
        };
    }

    private Task HandleWidgetGet(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async sm =>
        {
            var id = request.GetStringParam("id");
            if (string.IsNullOrEmpty(id))
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'id' parameter", ct);
                return;
            }

            var found = sm.GetScreenObjects().TryGetValue(id, out var widget);
            await client.WriteResponseAsync(request.Id, new { id, found, widget = found ? Secrets.SecretText.Redact(widget!) : null }, ct);
        });

    private Task HandleStatus(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async sm =>
        {
            await client.WriteResponseAsync(request.Id, new
            {
                // A command holds the runspace's exec gate for exactly as long as it runs; this is
                // the same fact the abandonment sweep consults, not a guess.
                isRunning = sm.IsExecuting,
                hasRunningJobs = sm.HasRunningJobs,
                cwd = sm.Cwd,
                // Whether THIS manager's runspace loaded PsBash — the one its bash-mode commands
                // are transpiled for and run on. The GUI's bash toggle warns from this; it used to
                // read a GUI-side runspace no command ran on. Fixed at construction, so no gate.
                psBashLoaded = sm.PsBashModuleLoaded,
                psBashError = sm.PsBashLoadError
            }, ct);
        });

    // ---- modules -------------------------------------------------------------------------

    private Task HandleModulesList(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async sm =>
        {
            var json = new StringBuilder();
            var errors = new StringBuilder();
            await sm.RunInternalAsync(SmModuleScripts.ListAvailable(SmModuleScripts.UserModulesPath()),
                o => json.Append(o.Content), e => errors.AppendLine(e), ModuleWait, ct);

            List<Dictionary<string, object?>> modules;
            try
            {
                modules = SmModuleScripts.ParseModules(json.ToString());
            }
            catch (JsonException ex)
            {
                RpcErrorScrub.LogFault("sm.modules.list parse", ex);
                await client.WriteResponseAsync(request.Id,
                    new { modules = Array.Empty<object>(), error = "Failed to parse the module list" }, ct);
                return;
            }

            // Loaded is a fact about one VERSION. Marking by name showed every installed version
            // of a loaded module as loaded, so none of them offered Import or Remove.
            var loaded = new HashSet<(string, Version?)>();
            var loadedErrors = new StringBuilder();
            await sm.RunInternalAsync(SmModuleScripts.ListLoaded,
                o =>
                {
                    if (SmModuleScripts.ParseNameVersion(o.Content) is { } m)
                        loaded.Add((m.Name.ToLowerInvariant(), ModuleVersionRange.ParseVersion(m.Version)));
                },
                e => loadedErrors.AppendLine(e), ModuleWait, ct);

            foreach (var mod in modules)
            {
                if (mod.TryGetValue("name", out var nameObj) && nameObj is string name)
                    mod["isLoaded"] = loaded.Contains((name.ToLowerInvariant(),
                        ModuleVersionRange.ParseVersion(mod.GetValueOrDefault("version") as string)));
            }

            await client.WriteResponseAsync(request.Id, new { modules }, ct);
        });

    private Task HandleModulesInstalled(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async sm =>
        {
            // `names` for "is it installed at all"; `modules` for "is a good enough version
            // installed", which is what resolving a package's dependencies asks.
            var modules = new List<object>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await sm.RunInternalAsync(SmModuleScripts.ListInstalled(SmModuleScripts.UserModulesPath()),
                o =>
                {
                    if (SmModuleScripts.ParseNameVersion(o.Content) is not { } m) return;
                    names.Add(m.Name);
                    modules.Add(new { name = m.Name, version = m.Version });
                },
                _ => { }, ModuleWait, ct);
            await client.WriteResponseAsync(request.Id, new { names, modules }, ct);
        });

    private Task HandleModulesImport(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithModuleNameAndVersion(client, request, ct, async (sm, name, version) =>
        {
            var error = await RunForError(sm,
                SmModuleScripts.Import(SmModuleScripts.UserModulesPath(), name, version), ct);
            await client.WriteResponseAsync(request.Id,
                error is null ? new { name, success = true, error = (string?)null }
                              : new { name, success = false, error = (string?)error }, ct);
        });

    /// <summary>
    /// Removes ONE installed module version (all of them only when no version is named). A module
    /// in the user module directory is deleted directly — that is where the panel installs, with
    /// no PowerShellGet record, so <c>Uninstall-Module</c> refused every module the panel itself
    /// had installed. Anything elsewhere is PowerShellGet's to uninstall.
    /// </summary>
    private Task HandleModulesRemove(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithModuleNameAndVersion(client, request, ct, async (sm, name, version) =>
        {
            var path = request.GetStringParam("path");
            if (path is not null && path.IndexOfAny(['\r', '\n', '\0']) >= 0)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Invalid module 'path' parameter", ct);
                return;
            }

            // Unload first (best effort — an unloaded module just says so), then remove.
            await sm.RunInternalAsync(SmModuleScripts.Unload(name, version), _ => { }, _ => { }, ModuleWait, ct);

            string? error;
            if (version is null)
            {
                error = await RunForError(sm, SmModuleScripts.Uninstall(name, null), ct);
            }
            else
            {
                var userModules = SmModuleScripts.UserModulesPath();
                string? moduleBase = null;
                await sm.RunInternalAsync(SmModuleScripts.ResolveModuleBase(userModules, name, version, path),
                    o => { var b = o.Content.Trim(); if (b.Length > 0) moduleBase ??= b; },
                    _ => { }, ModuleWait, ct);

                if (moduleBase is null)
                {
                    error = $"Module '{name}' version {version} is not installed on this host";
                }
                else if (SmModuleScripts.UserModuleDirectory(moduleBase, userModules, name, version) is { } directory)
                {
                    try
                    {
                        await Task.Run(() => SmModuleScripts.RemoveModuleDirectory(directory), ct);
                        error = null;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        RpcErrorScrub.LogFault("sm.modules.remove", ex);
                        error = "Could not remove the module's files; it may be in use by a running session";
                    }
                }
                else
                {
                    error = await RunForError(sm, SmModuleScripts.Uninstall(name, version), ct);
                }
            }

            await client.WriteResponseAsync(request.Id,
                error is null ? new { name, success = true, error = (string?)null }
                              : new { name, success = false, error = (string?)error }, ct);
        });

    private Task HandleModulesAddPath(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async sm =>
        {
            var path = request.GetStringParam("path");
            if (string.IsNullOrWhiteSpace(path) || path.IndexOfAny(['\r', '\n', '\0']) >= 0)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing or invalid 'path' parameter", ct);
                return;
            }

            var error = await RunForError(sm, SmModuleScripts.AddToModulePath(path), ct);
            await client.WriteResponseAsync(request.Id, new { success = error is null, error }, ct);
        });

    /// <summary>
    /// One slice of a module package on its way to <see cref="HandleModulesInstall"/>, which names it by <c>uploadId</c>.
    /// The sender waits for each answer, so at most one slice is on the way.
    /// </summary>
    private Task HandleModulesUpload(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async _ =>
        {
            byte[] slice;
            try
            {
                var encoded = request.GetStringParam("data") ?? "";
                slice = FileRpcHandler.Base64FitsCap(encoded, ModulePackageUploads.MaxSliceBytes) ? Convert.FromBase64String(encoded) : [];
            }
            catch (FormatException)
            {
                slice = [];
            }

            string? error;
            try
            {
                error = await _uploads.AddAsync(client.Id, request.GetStringParam("uploadId") ?? "",
                    FileRpcHandler.GetLongParam(request, "offset") ?? -1, FileRpcHandler.GetLongParam(request, "length") ?? 0, slice, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RpcErrorScrub.LogFault("sm.modules.upload", ex);
                error = CouldNotWrite;
            }
            // Its clean-up may have run before this upload was listed.
            if (LateRegistration.UndoIfClientGone(client, () => _uploads.DropAll(client.Id))) return;

            if (error is null) await client.WriteResponseAsync(request.Id, new { success = true }, ct);
            else await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, error, ct);
        });

    /// <summary>Asks for no session manager: a session that was closed is one reason to give up.</summary>
    private async Task HandleModulesDropUpload(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        _uploads.Drop(client.Id, request.GetStringParam("uploadId") ?? "");
        await client.WriteResponseAsync(request.Id, new { success = true }, ct);
    }

    /// <summary>The client is gone, and with it what it had not finished sending.</summary>
    internal void CleanupClient(string clientId) => _uploads.DropAll(clientId);

    private const string CouldNotWrite = "Could not write the module to this host's module directory";

    /// <summary>
    /// Installs a module package INTO THIS HOST's user module directory. The caller downloaded the
    /// package (the GUI machine is the one known to reach the gallery) and sent it (<c>sm.modules.upload</c>, or whole in
    /// <c>package</c> from a window of an older build); the
    /// extraction happens here, because "installed" means installed where the session runs. It used
    /// to be extracted on the GUI machine, whose path was then handed to the session — so a WSL/SSH
    /// session was told the install succeeded and never received a file.
    /// </summary>
    private Task HandleModulesInstall(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithModuleNameAndVersion(client, request, ct, async (sm, name, version) =>
        {
            if (version is null)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing module 'version' parameter", ct);
                return;
            }

            await using var package = request.GetStringParam("uploadId") is { Length: > 0 } uploadId
                ? _uploads.Take(client.Id, uploadId)
                : WholePackage(request);
            if (package is null)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing, invalid or incomplete module package", ct);
                return;
            }

            string? error = null;
            try
            {
                // Zip extraction is synchronous disk work; keep it off the dispatch thread.
                await Task.Run(() => ModulePackageInstaller.InstallStaged(
                    package, ModulesFolder(), name, version), ct);
            }
            catch (InvalidDataException ex)
            {
                // The installer's own fixed, client-safe refusals (bad path, too large, ...).
                error = ex.Message;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RpcErrorScrub.LogFault("sm.modules.install", ex);
                error = DiskRoom.IsDiskFull(ex) ? "This host's disk is full, so the module was not installed" : CouldNotWrite;
            }

            await client.WriteResponseAsync(request.Id,
                error is null ? new { name, success = true, installedVersion = (string?)version, error = (string?)null }
                              : new { name, success = false, installedVersion = (string?)null, error = (string?)error }, ct);
        });

    /// <summary>
    /// The package in the request itself. Bounded before the decode allocates: the check after it used to run on a 50 MB+
    /// array a caller could make arbitrarily large (up to the frame cap).
    /// </summary>
    private static MemoryStream? WholePackage(JsonRpcRequest request)
    {
        var encoded = request.GetStringParam("package") ?? "";
        if (encoded.Length == 0 || !FileRpcHandler.Base64FitsCap(encoded, FileRpcHandler.MaxFileBytes)) return null;
        try { return new MemoryStream(Convert.FromBase64String(encoded), writable: false); }
        catch (FormatException) { return null; }
    }

    private static async Task<string?> RunForError(SessionManagerInstance sm, string script, CancellationToken ct)
    {
        var errors = new StringBuilder();
        await sm.RunInternalAsync(script, _ => { }, e => errors.AppendLine(e), ModuleWait, ct);
        return errors.Length > 0 ? errors.ToString().Trim() : null;
    }

    private Task WithModuleNameAndVersion(ServerClient client, JsonRpcRequest request, CancellationToken ct,
        Func<SessionManagerInstance, string, string?, Task> action) =>
        WithManager(client, request, ct, async sm =>
        {
            var name = request.GetStringParam("name");
            var version = request.GetStringParam("version");
            if (!SmModuleScripts.IsValidName(name))
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing or invalid module 'name' parameter", ct);
                return;
            }
            if (!string.IsNullOrEmpty(version) && !SmModuleScripts.IsValidVersion(version))
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Invalid module 'version' parameter", ct);
                return;
            }
            await action(sm, name!, string.IsNullOrEmpty(version) ? null : version);
        });

    // ---- plumbing ------------------------------------------------------------------------

    /// <summary>
    /// Resolves the addressed manager and runs <paramref name="action"/>, mapping the two expected
    /// failures (unknown manager, runspace busy) to allowlisted messages and anything else to the
    /// opaque internal error with the fault logged here.
    /// </summary>
    private async Task WithManager(ServerClient client, JsonRpcRequest request, CancellationToken ct,
        Func<SessionManagerInstance, Task> action)
    {
        if (request.IsNotification) return;

        var id = request.GetStringParam("sessionManagerId") ?? request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(id))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionManagerId' parameter", ct);
            return;
        }

        if (!_sessionManagers.TryGetValue(id, out var sm))
        {
            await ReplySessionManagerNotFoundAsync(client, request, id, ct);
            return;
        }

        try
        {
            await action(sm);
        }
        catch (RunspaceBusyException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                RunspaceBusyException.UserMessage, ct);
        }
        catch (InvalidOperationException ex) when (ex.Message == SessionManagerInstance.StoppingMessage)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                SessionManagerInstance.StoppingMessage, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, request.Method, ex, ct);
        }
    }
}
