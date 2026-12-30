using System.Diagnostics;

namespace BeagleTerm.Statewalk;

/// <summary>
/// This program again, as a process of its own that plays one side of a model (<see cref="Mode"/>, and what it plays): it has a
/// pid and file locks of its own, as another daemon has. It answers each line it is told with one line, and ends with its input.
/// </summary>
sealed class SecondProcess : IDisposable
{
    public const string Mode = "second-process";
    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);
    private readonly Process _process;

    /// <summary>What <see cref="RunAsync"/> plays, by the first argument.</summary>
    private static Func<string, Task<string>> Playing(string[] args) => args switch
    {
        [Mode, FileStageRaceDriver.Writer, var leases, var history] => FileStageRaceDriver.Write(leases, history),
        [Mode, RestartRecordWritersDriver.Writer, var record, var instance] => RestartRecordWritersDriver.Write(record, instance),
        _ => throw new ArgumentException("nothing to play"),
    };

    public SecondProcess(params string[] plays) =>
        _process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, [typeof(SecondProcess).Assembly.Location, Mode, .. plays])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        })!;

    public async Task<string> AskAsync(string line)
    {
        await _process.StandardInput.WriteLineAsync(line);
        return await _process.StandardOutput.ReadLineAsync().WaitAsync(Bound * 1.5) ?? throw new InvalidOperationException("the second process has ended");
    }

    public static async Task<int> RunAsync(string[] args)
    {
        var answer = Playing(args);
        while (await Console.In.ReadLineAsync() is { } line) Console.WriteLine(await answer(line));
        return 0;
    }

    public void Dispose()
    {
        if (!_process.HasExited) _process.Kill();
        _process.WaitForExit();
        _process.Dispose();
    }
}
