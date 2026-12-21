using System.Text.Json.Nodes;
using BeagleTerm.Core.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// PowerShellLogging: the hosted SDK is quiet in syslog by default, and logs exactly as an admin configured the machine's
/// pwsh when one did. Each test works in its own temp directories, never the test host's own app directory.
/// </summary>
public sealed class PowerShellLoggingTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("bt-pslog-").FullName;
    string App => Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
    string Written => Path.Combine(App, PowerShellLogging.ConfigFileName);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    string AdminConfig(string json)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "opt", "pwsh-7")).FullName;
        var path = Path.Combine(dir, PowerShellLogging.ConfigFileName);
        File.WriteAllText(path, json);
        return path;
    }

    JsonObject Read() => (JsonObject)JsonNode.Parse(File.ReadAllText(Written))!;

    [Fact]
    public void No_logging_configured_for_the_machine_makes_the_sdk_quiet()
    {
        var other = AdminConfig("""{ "Microsoft.PowerShell:ExecutionPolicy": "RemoteSigned" }""");
        var why = PowerShellLogging.Apply(App, isWindows: false, [Path.Combine(_root, "missing.json"), other]);

        var o = Read();
        Assert.Equal("Error", (string?)o["LogLevel"]);
        Assert.Null(o["PowerShellPolicies"]);
        Assert.Contains("quiet", why);
    }

    [Fact]
    public void An_admins_script_block_logging_policy_is_copied_and_not_silenced()
    {
        var admin = AdminConfig("""
            // an admin's file, comments and all
            { "PowerShellPolicies": { "ScriptBlockLogging": { "EnableScriptBlockLogging": true, "EnableScriptBlockInvocationLogging": false },
                                      "ScriptExecution": { "ExecutionPolicy": "AllSigned" } } }
            """);
        var why = PowerShellLogging.Apply(App, isWindows: false, [admin]);

        var o = Read();
        Assert.Null(o["LogLevel"]);
        Assert.True((bool)o["PowerShellPolicies"]!["ScriptBlockLogging"]!["EnableScriptBlockLogging"]!);
        // only the logging settings are taken: an execution policy for pwsh is not the hosted SDK's
        Assert.Null(o["PowerShellPolicies"]!["ScriptExecution"]);
        Assert.Contains(admin, why);
    }

    [Fact]
    public void An_admins_log_level_is_copied()
    {
        var admin = AdminConfig("""{ "LogLevel": "Verbose" }""");
        PowerShellLogging.Apply(App, isWindows: false, [admin]);
        Assert.Equal("Verbose", (string?)Read()["LogLevel"]);
    }

    [Fact]
    public void A_policy_set_after_the_quiet_default_takes_over_at_the_next_start_and_its_removal_makes_it_quiet_again()
    {
        PowerShellLogging.Apply(App, isWindows: false, []);
        Assert.Equal("Error", (string?)Read()["LogLevel"]);

        var admin = AdminConfig("""{ "PowerShellPolicies": { "ScriptBlockLogging": { "EnableScriptBlockLogging": true } } }""");
        PowerShellLogging.Apply(App, isWindows: false, [admin]);
        Assert.Null(Read()["LogLevel"]);
        Assert.NotNull(Read()["PowerShellPolicies"]);

        File.Delete(admin);
        PowerShellLogging.Apply(App, isWindows: false, [admin]);
        Assert.Equal("Error", (string?)Read()["LogLevel"]);
        Assert.Null(Read()["PowerShellPolicies"]);
    }

    [Fact]
    public void Windows_writes_nothing_so_group_policy_decides()
    {
        var why = PowerShellLogging.Apply(App, isWindows: true, [AdminConfig("""{ "LogLevel": "Verbose" }""")]);
        Assert.False(File.Exists(Written));
        Assert.Contains("Group Policy", why);
    }

    [Fact]
    public void A_file_beside_the_app_that_sets_logging_itself_is_left_alone()
    {
        const string theirs = """{ "LogLevel": "Informational" }""";
        File.WriteAllText(Written, theirs);
        var why = PowerShellLogging.Apply(App, isWindows: false, []);
        Assert.Equal(theirs, File.ReadAllText(Written));
        Assert.Contains("left alone", why);
    }

    [Fact]
    public void Other_settings_in_the_file_are_kept_and_an_unchanged_decision_does_not_rewrite_it()
    {
        File.WriteAllText(Written, """{ "Microsoft.PowerShell:ExecutionPolicy": "RemoteSigned" }""");
        PowerShellLogging.Apply(App, isWindows: false, []);
        Assert.Equal("RemoteSigned", (string?)Read()["Microsoft.PowerShell:ExecutionPolicy"]);

        var stamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Written, stamp);
        PowerShellLogging.Apply(App, isWindows: false, []);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Written));
    }

    [Fact]
    public void The_test_host_reads_a_quiet_config_from_where_the_sdk_was_loaded()
    {
        // the directory PowerShell itself reads (runtimes/<os>/lib/<tfm>/ in this portable build, not the output root)
        var dir = PowerShellLogging.SdkDirectory();
        Assert.True(File.Exists(Path.Combine(dir, "System.Management.Automation.dll")), dir);
        var config = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(dir, PowerShellLogging.ConfigFileName)))!;
        Assert.Equal("Error", (string?)config["LogLevel"]);
    }

    [Fact]
    public void An_app_directory_it_cannot_write_is_reported_not_thrown()
    {
        var why = PowerShellLogging.Apply(Path.Combine(_root, "no", "such", "dir"), isWindows: false, []);
        Assert.Contains("could not write", why);
    }
}
