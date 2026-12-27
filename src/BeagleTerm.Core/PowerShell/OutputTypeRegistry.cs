using BeagleTerm.Core.Utilities;
using System.Collections.Concurrent;
using System.Management.Automation;
using System.Management.Automation.Runspaces;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Registry of well-known cmdlet output types with dynamic fallback via Get-Command reflection.
/// Used by the pipeline-aware completion system to determine upstream output types.
/// </summary>
public sealed class OutputTypeRegistry
{
    /// <summary>
    /// Static map of well-known cmdlets to their primary output .NET type names.
    /// These are the types most commonly returned by each cmdlet.
    /// </summary>
    private static readonly Dictionary<string, string[]> WellKnownOutputTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Get-ChildItem"] = ["System.IO.FileInfo", "System.IO.DirectoryInfo"],
        ["Get-Item"] = ["System.IO.FileInfo", "System.IO.DirectoryInfo"],
        ["Get-Process"] = ["System.Diagnostics.Process"],
        ["Get-Service"] = ["System.ServiceProcess.ServiceController"],
        ["Get-Content"] = ["System.String"],
        ["Get-Date"] = ["System.DateTime"],
        ["Get-Module"] = ["System.Management.Automation.PSModuleInfo"],
        ["Get-Command"] = ["System.Management.Automation.CommandInfo"],
        ["Get-Location"] = ["System.Management.Automation.PathInfo"],
        ["Get-Member"] = ["Microsoft.PowerShell.Commands.MemberDefinition"],
        ["Get-Variable"] = ["System.Management.Automation.PSVariable"],
        ["Get-Alias"] = ["System.Management.Automation.AliasInfo"],
        ["Get-PSDrive"] = ["System.Management.Automation.PSDriveInfo"],
        ["Get-Host"] = ["System.Management.Automation.Internal.InternalHost"],
        ["Get-Culture"] = ["System.Globalization.CultureInfo"],
        ["Get-EventLog"] = ["System.Diagnostics.EventLogEntry"],
        ["Get-WinEvent"] = ["System.Diagnostics.Eventing.Reader.EventLogRecord"],
        ["Get-NetAdapter"] = ["Microsoft.Management.Infrastructure.CimInstance"],
        ["Get-NetIPAddress"] = ["Microsoft.Management.Infrastructure.CimInstance"],
        ["Get-Disk"] = ["Microsoft.Management.Infrastructure.CimInstance"],
        ["Get-Volume"] = ["Microsoft.Management.Infrastructure.CimInstance"],
        ["Get-Package"] = ["Microsoft.PackageManagement.Packaging.SoftwareIdentity"],
        ["Get-InstalledModule"] = ["PSCustomObject"],
        ["Get-History"] = ["Microsoft.PowerShell.Commands.HistoryInfo"],
        ["Get-Job"] = ["System.Management.Automation.Job"],
        ["Get-Random"] = ["System.Int32"],
        ["Get-Unique"] = ["System.Object"],
        ["Import-Csv"] = ["PSCustomObject"],
        ["ConvertFrom-Json"] = ["PSCustomObject"],
        ["Test-Path"] = ["System.Boolean"],
        ["Test-Connection"] = ["System.Boolean"],
        ["Resolve-Path"] = ["System.Management.Automation.PathInfo"],
        ["Split-Path"] = ["System.String"],
        ["Join-Path"] = ["System.String"],
        ["Get-GitLog"] = ["BeagleGitCommit"],
        ["Get-GitStatus"] = ["BeagleGitStatus"],
        ["Get-GitBranch"] = ["BeagleGitBranch"],
        ["Get-GitRemote"] = ["BeagleGitRemote"],
        ["Get-GitDiff"] = ["BeagleGitDiff"],
        ["Show-GitDag"] = ["BeagleGitDag"],
        ["Show-GitHistory"] = ["BeagleGitHistory"],
        ["New-GitBranch"] = ["BeagleGitBranch"],
        ["New-GitCommit"] = ["BeagleGitCommit"],
        ["Get-GitBlame"] = ["BeagleGitBlame"],
        ["Get-GitStash"] = ["BeagleGitStash"],
        ["Get-GitReflog"] = ["BeagleGitReflog"],
        ["Get-GitTag"] = ["BeagleGitTag"],
        ["New-GitTag"] = ["BeagleGitTag"],
        ["Start-GitBisect"] = ["BeagleGitBisect"],
        ["Get-GitBisectStatus"] = ["BeagleGitBisect"],
        ["Step-GitBisect"] = ["BeagleGitBisect"],
        ["New-ApiSession"] = ["BeagleApiSession"],
        ["Get-ApiSession"] = ["BeagleApiSession"],
        ["Invoke-Api"] = ["BeagleApiResponse"],
        ["Get-Api"] = ["BeagleApiResponse"],
        ["Post-Api"] = ["BeagleApiResponse"],
        ["Put-Api"] = ["BeagleApiResponse"],
        ["Patch-Api"] = ["BeagleApiResponse"],
        ["Delete-Api"] = ["BeagleApiResponse"],
        ["Get-ApiHistory"] = ["BeagleApiHistory"],
        ["Test-ApiEndpoint"] = ["BeagleApiResponse"],
        ["New-DbConnection"] = ["BeagleDbSession"],
        ["Get-DbConnection"] = ["BeagleDbSession"],
        ["Invoke-Sql"] = ["BeagleDbQueryResult"],
        ["Get-DbSchema"] = ["BeagleDbTable"],
        ["Get-DbTable"] = ["BeagleDbTable"],
        ["Get-Files"] = ["BeagleFileEntry"],
        ["Find-Files"] = ["BeagleFileSearchResult"],
        ["Measure-DiskUsage"] = ["BeagleDiskUsageEntry"],
        ["Get-Process+"] = ["BeagleProcessEntry"],
        ["Get-ProcessTree"] = ["BeagleProcessEntry"],
        ["Get-Service+"] = ["BeagleServiceEntry"],
        ["Get-ServiceLog"] = ["BeagleServiceLog"],
        ["Get-ServiceConfig"] = ["PSCustomObject"],
        ["Get-NetworkConnection"] = ["BeagleConnectionEntry"],
        ["Get-NetworkListener"] = ["BeagleListenerEntry"],
        ["Get-NetworkInterface"] = ["BeagleInterfaceEntry"],
        ["Test-Connection+"] = ["BeaglePingResult"],
        ["Trace-Route+"] = ["BeagleTraceHop"],
        ["Test-Port"] = ["BeaglePortTestResult"],
        ["Get-CodeSymbol"] = ["BeagleCodeSymbol"],
        ["Get-CodeFunction"] = ["BeagleCodeFunction"],
        ["Get-CodeType"] = ["BeagleCodeType"],
        ["Search-Code"] = ["BeagleCodeSearchResult"],
        ["Measure-CodeComplexity"] = ["BeagleCodeComplexity"],
        ["Get-ProjectStats"] = ["PSCustomObject"],

        // PsBash transpiled commands — typed output
        ["Invoke-BashLs"] = ["PsBash.LsEntry"],
        ["Invoke-BashCat"] = ["PsBash.CatLine"],
        ["Invoke-BashGrep"] = ["PsBash.GrepMatch"],
        ["Invoke-BashRg"] = ["PsBash.RgMatch"],
        ["Invoke-BashWc"] = ["PsBash.WcResult"],
        ["Invoke-BashFind"] = ["PsBash.FindEntry"],
        ["Invoke-BashStat"] = ["PsBash.StatEntry"],
        ["Invoke-BashPs"] = ["PsBash.PsEntry"],
        ["Invoke-BashDu"] = ["PsBash.DuEntry"],
        ["Invoke-BashTree"] = ["PsBash.TreeEntry"],
        ["Invoke-BashEnv"] = ["PsBash.EnvEntry"],
        ["Invoke-BashDate"] = ["PsBash.DateOutput"],
        ["Invoke-BashSeq"] = ["PsBash.SeqOutput"],
        ["Invoke-BashExpr"] = ["PsBash.ExprOutput"],
        ["Invoke-BashTime"] = ["PsBash.TimeOutput"],
        ["Invoke-BashWhich"] = ["PsBash.WhichOutput"],
        ["Invoke-BashAlias"] = ["PsBash.AliasOutput"],
        ["Invoke-BashReadlink"] = ["PsBash.ReadlinkOutput"],
        ["Invoke-BashMktemp"] = ["PsBash.MktempOutput"],
        ["Invoke-BashType"] = ["PsBash.TypeOutput"],

        // PsBash transpiled commands — generic text output
        ["Invoke-BashEcho"] = ["PsBash.TextOutput"],
        ["Invoke-BashPrintf"] = ["PsBash.TextOutput"],
        ["Invoke-BashSort"] = ["PsBash.TextOutput"],
        ["Invoke-BashHead"] = ["PsBash.TextOutput"],
        ["Invoke-BashTail"] = ["PsBash.TextOutput"],
        ["Invoke-BashSed"] = ["PsBash.TextOutput"],
        ["Invoke-BashAwk"] = ["PsBash.TextOutput"],
        ["Invoke-BashCut"] = ["PsBash.TextOutput"],
        ["Invoke-BashTr"] = ["PsBash.TextOutput"],
        ["Invoke-BashUniq"] = ["PsBash.TextOutput"],
        ["Invoke-BashRev"] = ["PsBash.TextOutput"],
        ["Invoke-BashNl"] = ["PsBash.TextOutput"],
        ["Invoke-BashDiff"] = ["PsBash.TextOutput"],
        ["Invoke-BashComm"] = ["PsBash.TextOutput"],
        ["Invoke-BashColumn"] = ["PsBash.TextOutput"],
        ["Invoke-BashJoin"] = ["PsBash.TextOutput"],
        ["Invoke-BashPaste"] = ["PsBash.TextOutput"],
        ["Invoke-BashTee"] = ["PsBash.TextOutput"],
        ["Invoke-BashXargs"] = ["PsBash.TextOutput"],
        ["Invoke-BashJq"] = ["PsBash.TextOutput"],
        ["Invoke-BashCp"] = ["PsBash.TextOutput"],
        ["Invoke-BashMv"] = ["PsBash.TextOutput"],
        ["Invoke-BashRm"] = ["PsBash.TextOutput"],
        ["Invoke-BashMkdir"] = ["PsBash.TextOutput"],
        ["Invoke-BashRmdir"] = ["PsBash.TextOutput"],
        ["Invoke-BashTouch"] = ["PsBash.TextOutput"],
        ["Invoke-BashLn"] = ["PsBash.TextOutput"],
        ["Invoke-BashBasename"] = ["PsBash.TextOutput"],
        ["Invoke-BashDirname"] = ["PsBash.TextOutput"],
        ["Invoke-BashPwd"] = ["PsBash.TextOutput"],
        ["Invoke-BashHostname"] = ["PsBash.TextOutput"],
        ["Invoke-BashWhoami"] = ["PsBash.TextOutput"],
        ["Invoke-BashFold"] = ["PsBash.TextOutput"],
        ["Invoke-BashExpand"] = ["PsBash.TextOutput"],
        ["Invoke-BashUnexpand"] = ["PsBash.TextOutput"],
        ["Invoke-BashStrings"] = ["PsBash.TextOutput"],
        ["Invoke-BashSplit"] = ["PsBash.TextOutput"],
        ["Invoke-BashTac"] = ["PsBash.TextOutput"],
        ["Invoke-BashBase64"] = ["PsBash.TextOutput"],
        ["Invoke-BashMd5sum"] = ["PsBash.TextOutput"],
        ["Invoke-BashSha1sum"] = ["PsBash.TextOutput"],
        ["Invoke-BashSha256sum"] = ["PsBash.TextOutput"],
        ["Invoke-BashFile"] = ["PsBash.TextOutput"],
        ["Invoke-BashGzip"] = ["PsBash.TextOutput"],
        ["Invoke-BashTar"] = ["PsBash.TextOutput"],
        ["Invoke-BashYq"] = ["PsBash.TextOutput"],
        ["Invoke-BashXan"] = ["PsBash.TextOutput"],
        ["Invoke-BashSleep"] = ["PsBash.TextOutput"],
        ["Invoke-BashTrap"] = ["PsBash.TextOutput"],
    };

    /// <summary>
    /// Most command names kept in the dynamic cache. Keys are whatever the user typed in a
    /// pipeline, for as long as the session lives (days, in the daemon), so the cache is bounded:
    /// at the cap expired entries are swept, and if that frees nothing it starts over.
    /// </summary>
    public const int MaxDynamicEntries = 512;

    /// <summary>
    /// How long a resolved answer is trusted. A function can be redefined with another OutputType.
    /// </summary>
    public static readonly TimeSpan PositiveTtl = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long "no output type" is trusted. Short, because the usual reason is that the command
    /// does not exist YET — the module that defines it is imported a moment later — and a
    /// permanent negative made that command's completions wrong for the rest of the session.
    /// </summary>
    public static readonly TimeSpan NegativeTtl = TimeSpan.FromSeconds(10);

    private readonly record struct CacheEntry(string[]? Types, long ExpiresAt);

    /// <summary>
    /// Cache of dynamically resolved output types (cmdlet name -> type names), each with an expiry.
    /// </summary>
    private readonly ConcurrentDictionary<string, CacheEntry> _dynamicCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly TimeProvider _time;

    public OutputTypeRegistry(TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
    }

    // Test seams.
    internal int DynamicCacheCapacity { get; set; } = MaxDynamicEntries;
    internal int DynamicCacheCount => _dynamicCache.Count;

    private void CacheResult(string name, string[]? types)
    {
        var now = _time.GetTimestamp();
        var ttl = types is null ? NegativeTtl : PositiveTtl;
        var expiresAt = now + (long)(ttl.TotalSeconds * _time.TimestampFrequency);

        if (_dynamicCache.Count >= DynamicCacheCapacity && !_dynamicCache.ContainsKey(name))
        {
            foreach (var (key, entry) in _dynamicCache)
            {
                if (entry.ExpiresAt <= now)
                    _dynamicCache.TryRemove(key, out _);
            }
            if (_dynamicCache.Count >= DynamicCacheCapacity)
                _dynamicCache.Clear(); // all live: rebuilding is one Get-Command per name
        }

        _dynamicCache[name] = new CacheEntry(types, expiresAt);
    }

    /// <summary>
    /// Looks up output types for a cmdlet. Resolves aliases first, then checks
    /// the static map, and falls back to dynamic resolution via Get-Command.
    /// </summary>
    public string[]? GetOutputTypes(string commandName, Runspace? runspace = null)
    {
        // Resolve aliases to canonical cmdlet name
        var resolved = CommandAliasResolver.Resolve(commandName);

        // Check static map first
        if (WellKnownOutputTypes.TryGetValue(resolved, out var staticTypes))
            return staticTypes;

        // Check dynamic cache
        if (_dynamicCache.TryGetValue(resolved, out var cached))
        {
            if (cached.ExpiresAt > _time.GetTimestamp())
                return cached.Types;
            _dynamicCache.TryRemove(new KeyValuePair<string, CacheEntry>(resolved, cached));
        }

        // Dynamic fallback: query the runspace if available
        if (runspace != null)
        {
            var dynamicTypes = ResolveDynamically(resolved, runspace);
            CacheResult(resolved, dynamicTypes);
            return dynamicTypes;
        }

        // An expired entry with no runspace to ask: the answer is "unknown", as for a miss.
        return null;
    }

    /// <summary>
    /// Dynamically resolves output types by querying Get-Command in the runspace.
    /// </summary>
    private static string[]? ResolveDynamically(string cmdletName, Runspace runspace)
    {
        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = runspace;
            ps.AddCommand("Get-Command")
              .AddParameter("Name", cmdletName)
              .AddParameter("ErrorAction", "SilentlyContinue");

            var results = ps.Invoke();
            if (results.Count == 0 || ps.HadErrors)
                return null;

            var commandInfo = results[0].BaseObject as CommandInfo;
            if (commandInfo?.OutputType == null || commandInfo.OutputType.Count == 0)
                return null;

            var types = commandInfo.OutputType
                .Select(t => t.Type?.FullName ?? t.Name)
                .Where(t => !string.IsNullOrEmpty(t))
                .Distinct()
                .ToArray();

            return types.Length > 0 ? types : null;
        }
        catch (Exception ex)
        {
            CoreLog.Note("OutputTypeRegistry", $"Dynamic resolution failed for '{cmdletName}': {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Gets a simplified display name for a .NET type (e.g., "FileInfo" from "System.IO.FileInfo").
    /// </summary>
    public static string GetShortTypeName(string fullTypeName)
    {
        var lastDot = fullTypeName.LastIndexOf('.');
        return lastDot >= 0 ? fullTypeName[(lastDot + 1)..] : fullTypeName;
    }
}
