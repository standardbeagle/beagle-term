using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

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
    private readonly Task<string> _errors;
    private readonly Task _sent;

    private BctlRun(Process process, string document, bool keepOpen)
    {
        _process = process;
        _errors = process.StandardError.ReadToEndAsync();
        // bctl may not read before it has reached the session server, and a pipe holds less than a table: neither the
        // prompt nor Ctrl+C waits for the write.
        _sent = Task.Factory.StartNew(() => Send(document, keepOpen), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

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
        process.Start();
        var run = new BctlRun(process, document, keepOpen);
        new Thread(run.Read) { IsBackground = true, Name = "tbl" }.Start();
        return run;
    }

    private void Send(string document, bool keepOpen)
    {
        try
        {
            // The document is ASCII (Json), so the console's own encoding never touches it.
            var bytes = Encoding.ASCII.GetBytes(document + "\n");
            var stdin = _process.StandardInput.BaseStream;
            stdin.Write(bytes, 0, bytes.Length);
            stdin.Flush();
            if (!keepOpen) _process.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException)
        {
            /* bctl ended early: what it said is read in Read */
        }
    }

    /// <summary>What bctl wrote to standard error, without its own name in front.</summary>
    public string ErrorText
    {
        get
        {
            try
            {
                if (!_errors.Wait(EndMs)) return string.Empty;
                var text = _errors.Result.Trim();
                if (text.Length > 2000) text = text.Substring(0, 2000);
                return text.StartsWith("bctl: ", StringComparison.Ordinal) ? text.Substring(6) : text;
            }
            catch (AggregateException) { return string.Empty; /* the pipe went with bctl */ }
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

    /// <summary>
    /// Ends the wait at once. Closing standard input is what tells bctl; one that has not taken the whole document yet has
    /// published nothing and is ended.
    /// </summary>
    public void Cancel()
    {
        try { _cancel.Cancel(); } catch (ObjectDisposedException) { return; }
        EndInput();
    }

    private void EndInput()
    {
        try
        {
            if (_sent.IsCompleted) _process.StandardInput.Close();
            else _process.Kill();
        }
        catch (Exception ex) when (ex is IOException || ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception)
        {
            /* closed before, or bctl has gone */
        }
    }

    public void Dispose()
    {
        EndInput();
        // The prompt never waits for bctl: it is left to finish, and ended if it does not.
        Task.Run(() =>
        {
            try { if (!_process.WaitForExit(EndMs)) _process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception) { }
            finally { _process.Dispose(); }
        });
    }
}
