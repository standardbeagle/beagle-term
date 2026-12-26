namespace BeagleTerm.Web;

/// <summary>
/// <c>beagle-web [--port N] [--allow-host name[:port]]... [--wwwroot dir] [--instance name]
/// [--pages-host name:port]... [--pages-port N]</c>. Exit codes:
/// 0 stopped, 1 could not start (bad argument, port taken), 2 another web host holds this instance's lock. The
/// app's <c>WebHostLauncher</c> and <c>bctl web</c> read these.
/// <para>
/// <c>--instance</c> is <c>BEAGLETERM_INSTANCE</c> said on the command line, so the command line alone says
/// everything this host needs: an install that stops it starts it again from its recorded command line, and a
/// log-in entry (<c>bctl web start --at-login</c>) has no environment to carry. The arguments are also
/// published in web.json (<c>args</c>) for the app's own update path (<c>WebHostResume</c>).
/// </para>
/// </summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Contains("--version"))
        {
            Console.WriteLine("beagle-web " + (typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0"));
            return 0;
        }

        BeagleTerm.Utilities.WallClock.Note();

        // Out of the install directory: a working directory inside it pins it against the next install.
        BeagleTerm.Utilities.LaunchDirectory.LeaveInstallDirectory();

        var hosts = new List<string>();
        int? port = null;
        string? wwwroot = null;
        var pagesHosts = new List<string>();
        var pagesPort = WebHostOptions.DefaultPagesPort;
        for (var i = 0; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--serve": break;   // tolerated: the app forwards its own command line
                case "--allow-host" when value is not null: hosts.Add(value); i++; break;
                case "--port" when int.TryParse(value, out var p) && p is > 0 and <= 65535: port = p; i++; break;
                case "--pages-host" when value is not null: pagesHosts.Add(value); i++; break;
                case "--pages-port" when int.TryParse(value, out var q) && q is > 0 and <= 65535: pagesPort = q; i++; break;
                case "--wwwroot" when value is not null: wwwroot = value; i++; break;
                case "--instance" when !string.IsNullOrWhiteSpace(value):
                    // Before anything reads it: every path this host uses follows the instance.
                    Environment.SetEnvironmentVariable(BeagleTerm.Utilities.BeagleTermPaths.InstanceVariable, value);
                    i++;
                    break;
                default:
                    Console.Error.WriteLine($"beagle-web: unknown or incomplete argument {args[i]}");
                    return 1;
            }
        }

        WebHostOptions options;
        try
        {
            options = new WebHostOptions(port ?? WebHostOptions.DefaultPort, hosts,
                wwwroot ?? Path.Combine(AppContext.BaseDirectory, "wwwroot"), pagesHosts.FirstOrDefault(), pagesPort, [.. pagesHosts.Skip(1)]);
            _ = new WebRequestPolicy(() => 0, hosts);   // a bad --allow-host: say which, never start
            foreach (var pagesHost in pagesHosts) WebPageRelay.CheckHost(pagesHost, hosts);
            if (pagesHosts.Distinct(StringComparer.OrdinalIgnoreCase).Count() != pagesHosts.Count) throw new ArgumentException("--pages-host names the same address twice");
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine("beagle-web: " + ex.Message);
            return 1;
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; WebHostEnd.Stop("Ctrl+C", cts.Cancel); };
        using var signals = WebHostEnd.Watch(cts.Cancel);
        // Windows has no SIGTERM: a stop (bctl web stop, an install, an app update) sets this event instead.
        using var exitEvent = BeagleTerm.App.RemoteAccess.WebHostExitEvent.Listen(() => WebHostEnd.Stop("its exit event (bctl web stop, an install or an update)", cts.Cancel));
        return WebHost.RunAsync(options, cts.Token, args).GetAwaiter().GetResult();
    }
}
