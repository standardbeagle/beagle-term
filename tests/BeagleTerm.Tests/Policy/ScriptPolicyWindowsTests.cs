using BeagleTerm.PowerShell;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Policy;

/// <summary>A real refusal by a real PowerShell, as the terminal shows it. The policy is changed for this process only, and put back.</summary>
[Collection("ProcessEnvironment")]
public class ScriptPolicyWindowsTests
{
    [SkippableFact]
    public async Task ADownloadedScript_IsRefusedAndExplained_AndRunsOnceUnblocked()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "only Windows has execution policies");
        using var host = new PowerShellHost("policy");
        var dir = Directory.CreateTempSubdirectory("bt-policy-").FullName;
        var before = Environment.GetEnvironmentVariable("PSExecutionPolicyPreference");
        try
        {
            var script = Path.Combine(dir, "said.ps1");
            File.WriteAllText(script, "'it ran'");
            File.WriteAllText(script + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");

            await Run(host, "Set-ExecutionPolicy RemoteSigned -Scope Process -Force");
            var (_, refused) = await Run(host, $"& '{script}'");
            Assert.Contains("The PowerShell setting of this session", refused);
            Assert.Contains($"Unblock-File -LiteralPath '{script}'", refused);

            var (ran, nothing) = await Run(host, $"Unblock-File -LiteralPath '{script}'; & '{script}'");
            Assert.Contains("it ran", ran);
            Assert.Equal("", nothing);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PSExecutionPolicyPreference", before);
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task<(string Output, string Errors)> Run(PowerShellHost host, string command)
    {
        var output = new List<string>();
        var errors = new List<string>();
        try { await host.ExecuteAsync(command, o => output.Add(o.Content), o => output.Add($"{o.DisplayName}"), errors.Add); }
        catch (System.Management.Automation.RuntimeException ex)
        {
            errors.Add(BeagleTerm.SessionServer.PsRpcHandler.DescribeExecFault("test", ex));
        }
        return (string.Join("\n", output), string.Join("\n", errors));
    }
}
