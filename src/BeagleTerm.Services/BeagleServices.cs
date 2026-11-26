using BeagleTerm.PowerShell.Api;
using BeagleTerm.PowerShell.Code;
using BeagleTerm.PowerShell.Converters;
using BeagleTerm.PowerShell.Data;
using BeagleTerm.PowerShell.FileSystem;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.PowerShell.Network;
using BeagleTerm.PowerShell.Process;
using BeagleTerm.PowerShell.Secrets;
using BeagleTerm.PowerShell.ServiceMgmt;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Provides the full set of BeagleTerm converters and service registrations
/// for the desktop app's PowerShellHost instances.
/// </summary>
public static class BeagleServices
{
    public static IObjectTypeConverter[] Converters =>
    [
        new PsBashObjectConverter(),
        new GitObjectConverter(),
        new ApiObjectConverter(),
        new DbObjectConverter(),
        new FileSystemObjectConverter(),
        new ProcessObjectConverter(),
        new ServiceObjectConverter(),
        new NetworkObjectConverter(),
        new CodeObjectConverter(),
        new PluginWidgetConverter(),
        new PsBashObjectConverter(),
    ];

    public static ServiceRegistration[] Registrations =>
    [
        new("__BeagleGitService",        new GitService(),               "GitFunctions.ps1",        "git"),
        new("__BeagleApiService",        new ApiService(),               "ApiFunctions.ps1",        "API"),
        new("__BeagleDbService",         new DbService(),                "DbFunctions.ps1",         "DB"),
        new("__BeagleFileSystemService", new FileSystemService(),        "FileSystemFunctions.ps1", "file system"),
        new("__BeagleProcessService",    new ProcessService(),           "ProcessFunctions.ps1",    "process"),
        new("__BeagleServiceService",    new ServiceManagementService(), "ServiceFunctions.ps1",    "service"),
        new("__BeagleNetworkService",    new NetworkService(),           "NetworkFunctions.ps1",    "network"),
        new("__BeagleCodeService",       new CodeAnalysisService(),      "CodeFunctions.ps1",       "code"),
        new("__BeagleSecretService",     new SecretService(),            "SecretFunctions.ps1",     "secrets"),
    ];
}
