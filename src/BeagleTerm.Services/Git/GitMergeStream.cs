using System.Diagnostics;
using System.Text;
using BeagleTerm.Utilities;
using GitProcess = System.Diagnostics.Process;

namespace BeagleTerm.PowerShell.Git;

/// <summary>
/// One <c>git merge-tree --stdin</c> that answers merge after merge, each one free to build on the tree the last
/// one wrote. Starting git costs more than a merge does (on Windows by far), so a branch is replayed in one process.
/// Needs git 2.49: an older one keeps its answers in a buffer until its input ends.
/// </summary>
internal sealed class GitMergeStream : IDisposable
{
    internal static readonly Version MinimumGit = new(2, 49);

    private readonly GitProcess _process;
    private readonly TimeSpan _silence;
    private readonly char[] _buffer = new char[4096];
    private int _at;
    private int _filled;

    /// <param name="silence">How long one merge may take before the process counts as hung.</param>
    public GitMergeStream(string workDir, IReadOnlyDictionary<string, string> environment, TimeSpan silence)
    {
        _silence = silence;
        var utf8 = new UTF8Encoding(false);
        var start = new ProcessStartInfo(LaunchDirectory.Program("git"), ["merge-tree", "--write-tree", "--stdin", "--no-messages"])
        {
            WorkingDirectory = workDir,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var (key, value) in environment) start.Environment[key] = value;
        _process = new GitProcess { StartInfo = start };
        GitServiceBase.Started.Value?.Invoke([.. start.ArgumentList]);
        _process.Start();
        // Read and, with no handler, dropped: a full stderr pipe would stall git.
        _process.BeginErrorReadLine();
    }

    /// <summary>The merged tree and the files in conflict, or null when git gave no whole answer.</summary>
    public async Task<(string Tree, IReadOnlyList<HistoryConflict> Conflicts)?> MergeAsync(
        string mergeBase, string ours, string theirs, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_silence);
        try
        {
            await _process.StandardInput.WriteAsync($"{mergeBase} -- {ours} {theirs}\n".AsMemory(), limit.Token).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(limit.Token).ConfigureAwait(false);

            // "<1 clean | 0 conflict>", the tree, each side of each conflicted file, then an empty field.
            var fields = new List<string>();
            long length = 0;
            while (await FieldAsync(limit.Token).ConfigureAwait(false) is { } field)
            {
                if (field.Length == 0)
                    return fields switch
                    {
                        ["1", var tree] => (tree, []),
                        ["0", var tree, _, ..] when HistoryConflict.Read(fields.Skip(2)) is { } conflicts => (tree, conflicts),
                        _ => null,
                    };
                if ((length += field.Length) > GitServiceBase.MaxCapturedOutputBytes) return null;
                fields.Add(field);
            }
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>The text up to the next NUL, or null at the end of the output.</summary>
    private async ValueTask<string?> FieldAsync(CancellationToken ct)
    {
        var text = new StringBuilder();
        while (true)
        {
            if (_at == _filled)
            {
                (_at, _filled) = (0, await _process.StandardOutput.ReadAsync(_buffer.AsMemory(), ct).ConfigureAwait(false));
                if (_filled == 0) return null;
            }
            var end = Array.IndexOf(_buffer, '\0', _at, _filled - _at);
            var stop = end < 0 ? _filled : end;
            text.Append(_buffer, _at, stop - _at);
            _at = end < 0 ? stop : stop + 1;
            if (end >= 0) return text.ToString();
            if (text.Length > GitServiceBase.MaxCapturedOutputBytes) return null;
        }
    }

    /// <summary>Ends git and waits until it is gone: it holds files in a folder the caller deletes next.</summary>
    public void Dispose()
    {
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            _process.WaitForExit(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
        _process.Dispose();
    }
}
