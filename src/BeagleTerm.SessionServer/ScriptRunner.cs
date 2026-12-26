using System.Management.Automation.Language;
using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Executes a PowerShell script file using PowerShellHost and writes results
/// to stdout in either JSON (newline-delimited) or human-readable format.
/// </summary>
internal static class ScriptRunner
{
    public static async Task<int> RunAsync(string scriptPath, bool jsonOutput)
    {
        if (!File.Exists(scriptPath))
        {
            Console.Error.WriteLine($"File not found: {scriptPath}");
            return 2;
        }

        var scriptContent = await File.ReadAllTextAsync(scriptPath);
        var hadError = false;

        using var host = new PowerShellHost("script-runner");

        // Under a script policy PowerShell judges the file itself: a refused one doesn't run, an approved one isn't limited.
        if (host.LanguageLimit is not null && Path.GetExtension(scriptPath).Equals(".ps1", StringComparison.OrdinalIgnoreCase))
            scriptContent = $"& '{CodeGeneration.EscapeSingleQuotedStringContent(Path.GetFullPath(scriptPath))}'";

        // Set location to the script's directory so relative paths work
        var scriptDir = Path.GetDirectoryName(Path.GetFullPath(scriptPath));
        if (!string.IsNullOrEmpty(scriptDir))
        {
            await host.ExecuteAsync(
                $"Set-Location -LiteralPath '{CodeGeneration.EscapeSingleQuotedStringContent(scriptDir)}'",
                _ => { }, _ => { }, _ => { });
        }

        try
        {
            void OnOutput(OutputBlock output)
            {
                if (jsonOutput)
                {
                    var streamName = output.Stream switch
                    {
                        OutputStream.Stdout => "output",
                        OutputStream.Warning => "warning",
                        OutputStream.Verbose => "verbose",
                        OutputStream.Debug => "debug",
                        OutputStream.Information => "information",
                        _ => "output"
                    };
                    WriteJsonLine(new { type = "output", content = output.Content, stream = streamName });
                }
                else
                {
                    var prefix = output.Stream switch
                    {
                        OutputStream.Warning => "WARNING: ",
                        OutputStream.Verbose => "VERBOSE: ",
                        OutputStream.Debug => "DEBUG: ",
                        _ => ""
                    };
                    Console.WriteLine($"{prefix}{output.Content}");
                }
            }
            host.SayLimitOnce(OnOutput);
            await host.ExecuteAsync(
                scriptContent,
                OnOutput,
                obj =>
                {
                    if (jsonOutput)
                    {
                        WriteJsonLine(new
                        {
                            type = "object",
                            typeName = obj.TypeName,
                            properties = obj.Properties
                        });
                    }
                    else
                    {
                        Console.WriteLine(obj.DisplayName);
                    }
                },
                error =>
                {
                    hadError = true;
                    if (jsonOutput)
                    {
                        WriteJsonLine(new { type = "error", message = error });
                    }
                    else
                    {
                        Console.Error.WriteLine(error);
                    }
                });
        }
        catch (Exception ex)
        {
            hadError = true;
            if (jsonOutput)
            {
                WriteJsonLine(new { type = "error", message = ex.Message });
            }
            else
            {
                Console.Error.WriteLine(ex.Message);
            }
        }

        var exitCode = hadError ? 1 : 0;
        var cwd = host.GetCurrentDirectory();

        if (jsonOutput)
        {
            WriteJsonLine(new { type = "complete", exitCode, cwd });
        }

        return exitCode;
    }

    private static void WriteJsonLine(object value)
    {
        Console.WriteLine(JsonSerializer.Serialize(value, JsonOptions));
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };
}
