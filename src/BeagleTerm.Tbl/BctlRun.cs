using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;

namespace BeagleTerm.Tbl;

/// <summary>One step bctl reports: a JSON object per line (<c>bctl widget pick</c>, <c>widget publish --prompt</c>).</summary>
[DataContract]
internal sealed class Step
{
    [DataMember(Name = "state")] public string? State { get; set; }
    [DataMember(Name = "window")] public bool? Window { get; set; }
    [DataMember(Name = "rows")] public string[]? Rows { get; set; }
    [DataMember(Name = "reason")] public string? Reason { get; set; }
    [DataMember(Name = "message")] public string? Message { get; set; }
}

/// <summary>
/// The bctl behind one table. It is started without a console window and proves which terminal it is by the variables it
/// inherits: nothing here reads them. The document goes in on standard input, never on a command line others can list.
/// </summary>
internal sealed class BctlRun : IDisposable
{
    /// <summary>How long bctl may take to end by itself once told to; it tells the session server the wait is over.</summary>
    private const int EndMs = 3000;

    private readonly Process _process;
    private readonly BlockingCollection<Step> _steps = new BlockingCollection<Step>();
    private readonly CancellationTokenSource _cancel = new CancellationTokenSource();
    private readonly StringBuilder _errors = new StringBuilder();

    private BctlRun(Process process) => _process = process;

    public static BctlRun Start(string bctl, string arguments, string document, bool keepOpen)
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo(bctl, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            },
        };
        var run = new BctlRun(process);
        process.ErrorDataReceived += run.OnError;
        process.Start();
        process.BeginErrorReadLine();
        new Thread(run.Read) { IsBackground = true, Name = "tbl" }.Start();
        try
        {
            // The document is ASCII (Json), so the console's own encoding never touches it.
            var bytes = Encoding.ASCII.GetBytes(document + "\n");
            var stdin = process.StandardInput.BaseStream;
            stdin.Write(bytes, 0, bytes.Length);
            stdin.Flush();
            if (!keepOpen) process.StandardInput.Close();
        }
        catch (IOException) { /* it ended early; what it said is read below */ }
        return run;
    }

    private void OnError(object sender, DataReceivedEventArgs e)
    {
        lock (_errors) if (e.Data is { } line && _errors.Length < 2000) _errors.AppendLine(line);
    }

    /// <summary>What bctl wrote to standard error, without its own name in front.</summary>
    public string ErrorText
    {
        get
        {
            if (_process.WaitForExit(EndMs)) _process.WaitForExit(); // the second call lets the last line arrive
            lock (_errors)
            {
                var text = _errors.ToString().Trim();
                return text.StartsWith("bctl: ", StringComparison.Ordinal) ? text.Substring(6) : text;
            }
        }
    }

    private void Read()
    {
        try
        {
            var json = new DataContractJsonSerializer(typeof(Step));
            while (_process.StandardOutput.ReadLine() is { } line)
            {
                if (!line.StartsWith("{", StringComparison.Ordinal)) continue;
                try
                {
                    using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(line));
                    if (json.ReadObject(bytes) is Step step) _steps.Add(step);
                }
                catch (SerializationException) { /* not a step */ }
            }
        }
        catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException) { /* disposed under the read */ }
        finally
        {
            try { _steps.CompleteAdding(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>The next step, or null once bctl has ended or the wait was cancelled.</summary>
    public Step? Next()
    {
        try { return _steps.TryTake(out var step, Timeout.Infinite, _cancel.Token) ? step : null; }
        catch (OperationCanceledException) { return null; }
    }

    /// <summary>Ends the wait at once. Closing standard input is what tells bctl.</summary>
    public void Cancel()
    {
        try { _cancel.Cancel(); } catch (ObjectDisposedException) { return; }
        CloseInput();
    }

    private void CloseInput()
    {
        try { _process.StandardInput.Close(); }
        catch (Exception ex) when (ex is IOException || ex is InvalidOperationException) { /* closed before, or bctl has gone */ }
    }

    public void Dispose()
    {
        CloseInput();
        // The prompt never waits for bctl: it is left to finish, and ended if it does not.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { if (!_process.WaitForExit(EndMs)) _process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception) { }
            finally { _process.Dispose(); }
        });
    }
}
