using BeagleTerm.Utilities;
using PsBash.Core;

namespace BeagleTerm.PowerShell;

/// <summary>
/// The process's one current folder, shared by every session in it: which session's folder it is, and until when.
///
/// <para>
/// .NET code a line calls with a relative name (<c>[IO.File]::ReadAllText('f')</c>) goes by the process. ps-bash itself
/// asks the session since 0.15.14; before, its redirects and <c>pushd</c> went by the process too. So a line that runs holds a
/// <see cref="Stay"/>: the process goes to its session's folder, follows it when the session moves, and when the line
/// ends goes to the folder of a line that is still running, or, after the last one, to
/// <see cref="LaunchDirectory.ForDaemon"/>. It never stays behind: on Windows a process's current folder cannot be
/// deleted or renamed, so a user could not remove a folder every session had long left.
/// </para>
/// <para>
/// <c>PWD</c> and <c>OLDPWD</c> of the process go with it, because ps-bash's own code and a program started without
/// the session's environment read those; outside a line the process has neither. <c>$PWD</c> in a line is the session's
/// own (<see cref="SessionEnvironment"/>).
/// </para>
/// </summary>
internal static class ProcessFolder
{
    private static readonly object Gate = new();
    // Who needs the process somewhere, the one that began or moved last at the end.
    private static readonly List<Stay> Stays = [];

    /// <summary>Something that needs the process in a folder until it is disposed. Disposing it again is safe.</summary>
    internal sealed class Stay : IDisposable
    {
        internal string? Folder { get; private set; }
        internal string? Previous { get; private set; }

        /// <summary>Moves the process to <paramref name="folder"/>, whose session came from <paramref name="previous"/>.</summary>
        /// <exception cref="IOException">The folder cannot be entered (others: see <see cref="Refused"/>); nothing moved.</exception>
        internal void MoveTo(string folder, string? previous)
        {
            lock (Gate)
            {
                if (!Stays.Remove(this)) return; // the line has ended
                Stays.Add(this);
                Place(folder, previous);
                (Folder, Previous) = (folder, previous);
            }
        }

        public void Dispose()
        {
            lock (Gate)
            {
                Stays.Remove(this);
                // Also when it was gone already: a line of a closed session ends later, and ps-bash's subshell puts the
                // process back into its folder on the way out.
                Settle();
            }
        }
    }

    /// <summary>A line begins. The process moves with the first <see cref="Stay.MoveTo"/>.</summary>
    internal static Stay Begin()
    {
        var stay = new Stay();
        lock (Gate) Stays.Add(stay);
        return stay;
    }

    /// <summary>
    /// Puts the process where it belongs now: with the last line still running, else out of every user's folder. For
    /// code outside a line that may have moved it, too (a session's startup file).
    /// </summary>
    internal static void Settle()
    {
        lock (Gate)
        {
            for (var i = Stays.Count - 1; i >= 0; i--)
            {
                if (Stays[i].Folder is not { } folder) continue;
                try
                {
                    Place(folder, Stays[i].Previous);
                    return;
                }
                catch (Exception ex) when (Refused(ex)) { /* gone since: that line has nowhere to be */ }
            }
            SetVariables(null, null);
            LaunchDirectory.EnterDaemonDirectory();
        }
    }

    /// <summary>What setting the current folder throws when the system refuses it.</summary>
    internal static bool Refused(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException;

    private static void Place(string folder, string? previous)
    {
        Environment.CurrentDirectory = folder;
        SetVariables(BashPath.ToShell(folder), previous);
    }

    private static void SetVariables(string? pwd, string? oldPwd)
    {
        Environment.SetEnvironmentVariable("PWD", pwd);
        Environment.SetEnvironmentVariable("OLDPWD", oldPwd);
    }
}
